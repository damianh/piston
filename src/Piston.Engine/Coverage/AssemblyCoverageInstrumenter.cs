// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using Piston.Engine.Execution;
using Piston.Engine.Services;

namespace Piston.Engine.Coverage;

/// <summary>Outcome of attempting to instrument a compiled managed assembly for shadow coverage.</summary>
internal enum AssemblyInstrumentationOutcome
{
    /// <summary>The assembly was rewritten with sequence-point/branch probes and/or test scope wrappers.</summary>
    Instrumented,

    /// <summary>The assembly is valid managed code on a supported runtime, but needed no probes or wrappers.</summary>
    Unchanged,

    /// <summary>The assembly uses an unsupported runtime/symbol format and requires fallback to run-level collectors.</summary>
    Unsupported,
}

/// <summary>Result of inspecting or rewriting one assembly (or loading its cached rewrite by MVID).</summary>
internal sealed record AssemblyInstrumentationResult(
    AssemblyInstrumentationOutcome Outcome,
    Guid OriginalMvid,
    ModuleCoverageManifest? Manifest,
    string? InstrumentedAssemblyPath = null,
    string? InstrumentedPdbPath = null,
    string? UnsupportedReason = null);

/// <summary>
/// Rewrites managed assemblies with <see cref="Mono.Cecil"/> to record sequence-point and branch hits in
/// <c>Piston.CoverageRuntime</c> and to wrap test/lifecycle methods in <c>AsyncLocal</c> execution scopes.
/// Cached on disk by original MVID so unchanged project builds pay zero rewrite cost.
/// </summary>
internal static class AssemblyCoverageInstrumenter
{
    public const string CacheSchemaTag = "v2";

    private const string ExcludeFromCodeCoverageFullName =
        "System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute";
    private const string TargetFrameworkAttributeFullName =
        "System.Runtime.Versioning.TargetFrameworkAttribute";
    private const string CompilerGeneratedAttributeFullName =
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute";

    private static readonly HashSet<string> StateMachineAttributeNames = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
    };

    private static readonly HashSet<string> DirectTestAttributeNames = new(StringComparer.Ordinal)
    {
        "Xunit.FactAttribute",
        "Xunit.TheoryAttribute",
        "NUnit.Framework.TestAttribute",
        "NUnit.Framework.TestCaseAttribute",
        "NUnit.Framework.TestCaseSourceAttribute",
        "NUnit.Framework.TheoryAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.DataTestMethodAttribute",
        "TUnit.Core.TestAttribute",
    };

    private static readonly HashSet<string> BaseTestAttributeNames = new(StringComparer.Ordinal)
    {
        "Xunit.FactAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
        "NUnit.Framework.TestAttribute",
        "NUnit.Framework.TestCaseAttribute",
        "NUnit.Framework.TestCaseSourceAttribute",
        "NUnit.Framework.TheoryAttribute",
        "NUnit.Framework.CombiningStrategyAttribute",
        "TUnit.Core.TestAttribute",
    };

    private static readonly HashSet<string> LifecycleAttributeNames = new(StringComparer.Ordinal)
    {
        "NUnit.Framework.SetUpAttribute",
        "NUnit.Framework.TearDownAttribute",
        "NUnit.Framework.OneTimeSetUpAttribute",
        "NUnit.Framework.OneTimeTearDownAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestCleanupAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.ClassInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.ClassCleanupAttribute",
        "TUnit.Core.BeforeAttribute",
        "TUnit.Core.AfterAttribute",
    };

    private static readonly HashSet<string> LifecycleMethodNames = new(StringComparer.Ordinal)
    {
        "InitializeAsync",
        "DisposeAsync",
        "Dispose",
    };

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly ConcurrentDictionary<string, Lock> EntryLocks = new(PathComparer);

    /// <summary>Reads the MVID of a managed PE assembly without locking it, or returns <see langword="null"/>.</summary>
    public static Guid? TryReadMvid(string assemblyPath)
    {
        try
        {
            using var stream = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                return null;
            }

            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(peReader);
            var mvidHandle = metadata.GetModuleDefinition().Mvid;
            return metadata.GetGuid(mvidHandle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Instruments <paramref name="assemblyPath"/> or returns the MVID-cached result under <paramref name="cacheRoot"/>.
    /// Never modifies <paramref name="assemblyPath"/> in place.
    /// </summary>
    public static AssemblyInstrumentationResult InstrumentOrGetCached(
        string assemblyPath,
        string cacheRoot,
        string runtimeAssemblyPath,
        IReadOnlyList<string> searchDirectories,
        string? sourceRoot,
        bool includeAllWatchedSources,
        IReadOnlyList<string>? excludedSourceDirectories = null)
    {
        if (TryReadMvid(assemblyPath) is not { } originalMvid || originalMvid == Guid.Empty)
        {
            return new AssemblyInstrumentationResult(
                AssemblyInstrumentationOutcome.Unsupported,
                Guid.Empty,
                null,
                UnsupportedReason: $"'{Path.GetFileName(assemblyPath)}' is not a managed assembly.");
        }

        // Include source filter mode, source root, and excluded directories in the cache key so different policies never collide.
        var policyKey = ComputePolicyKey(sourceRoot, includeAllWatchedSources, excludedSourceDirectories);
        var entryDir = Path.Combine(cacheRoot, $"{originalMvid:N}-{CacheSchemaTag}-{policyKey}");
        var fileName = Path.GetFileName(assemblyPath);
        var pdbFileName = Path.ChangeExtension(fileName, ".pdb");
        var cachedDllPath = Path.Combine(entryDir, fileName);
        var cachedPdbPath = Path.Combine(entryDir, pdbFileName);
        var manifestPath = Path.Combine(entryDir, "manifest.json");

        if (TryLoadCachedResult(originalMvid, manifestPath, cachedDllPath, cachedPdbPath) is { } fastHit)
        {
            return fastHit;
        }

        // Serialize instrumentation per cache entry so concurrent projects sharing an assembly never race on cache writes.
        var entryLock = EntryLocks.GetOrAdd(entryDir, static _ => new Lock());
        lock (entryLock)
        {
            if (TryLoadCachedResult(originalMvid, manifestPath, cachedDllPath, cachedPdbPath) is { } cachedHit)
            {
                return cachedHit;
            }

            return InstrumentAndCache(
                assemblyPath,
                originalMvid,
                entryDir,
                cachedDllPath,
                cachedPdbPath,
                manifestPath,
                runtimeAssemblyPath,
                searchDirectories,
                sourceRoot,
                includeAllWatchedSources,
                excludedSourceDirectories ?? []);
        }
    }

    private static AssemblyInstrumentationResult? TryLoadCachedResult(
        Guid originalMvid,
        string manifestPath,
        string cachedDllPath,
        string cachedPdbPath)
    {
        if (ModuleCoverageManifest.TryLoad(manifestPath) is not { } cachedManifest)
        {
            return null;
        }

        if (!cachedManifest.HasInstrumentation)
        {
            return new AssemblyInstrumentationResult(
                AssemblyInstrumentationOutcome.Unchanged,
                originalMvid,
                cachedManifest);
        }

        if (File.Exists(cachedDllPath))
        {
            return new AssemblyInstrumentationResult(
                AssemblyInstrumentationOutcome.Instrumented,
                originalMvid,
                cachedManifest,
                cachedDllPath,
                File.Exists(cachedPdbPath) ? cachedPdbPath : null);
        }

        return null;
    }

    private static string ComputePolicyKey(
        string? sourceRoot,
        bool includeAllWatchedSources,
        IReadOnlyList<string>? excludedSourceDirectories)
    {
        var modeKey = includeAllWatchedSources ? "all" : "filtered";
        var sb = new StringBuilder();
        _ = sb.Append(modeKey).Append('\0');
        _ = sb.Append(NormalizePolicyPath(sourceRoot)).Append('\0');

        if (!includeAllWatchedSources && excludedSourceDirectories is { Count: > 0 })
        {
            var normalized = excludedSourceDirectories
                .Where(static dir => !string.IsNullOrWhiteSpace(dir))
                .Select(NormalizePolicyPath)
                .Distinct(PathComparer)
                .Order(PathComparer);
            foreach (var dir in normalized)
            {
                _ = sb.Append(dir).Append('\0');
            }
        }

        Span<byte> hash = stackalloc byte[32];
        _ = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()), hash);
        return $"{modeKey}-{Convert.ToHexStringLower(hash[..8])}";
    }

    private static string NormalizePolicyPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string full;
        try
        {
            full = PathNormalizer.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = path;
        }

        full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    private static AssemblyInstrumentationResult InstrumentAndCache(
        string assemblyPath,
        Guid originalMvid,
        string entryDir,
        string cachedDllPath,
        string cachedPdbPath,
        string manifestPath,
        string runtimeAssemblyPath,
        IReadOnlyList<string> searchDirectories,
        string? sourceRoot,
        bool includeAllWatchedSources,
        IReadOnlyList<string> excludedSourceDirectories)
    {
        var pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
        var hasStandalonePdb = File.Exists(pdbPath);
        if (hasStandalonePdb && !IsPortablePdbFile(pdbPath))
        {
            return new AssemblyInstrumentationResult(
                AssemblyInstrumentationOutcome.Unsupported,
                originalMvid,
                null,
                UnsupportedReason: $"'{Path.GetFileName(pdbPath)}' is a legacy Windows PDB rather than a Portable PDB.");
        }

        using var resolver = new InMemoryAssemblyResolver(searchDirectories);
        var readerParams = new ReaderParameters
        {
            AssemblyResolver = resolver,
            InMemory = true,
            ReadingMode = ReadingMode.Immediate,
            ReadSymbols = false,
        };

        ModuleDefinition module;
        try
        {
            module = ModuleDefinition.ReadModule(assemblyPath, readerParams);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidOperationException)
        {
            return new AssemblyInstrumentationResult(
                AssemblyInstrumentationOutcome.Unsupported,
                originalMvid,
                null,
                UnsupportedReason: $"Cannot read assembly '{Path.GetFileName(assemblyPath)}': {ex.Message}");
        }

        using (module)
        {
            if ((module.Attributes & ModuleAttributes.ILOnly) == 0)
            {
                return new AssemblyInstrumentationResult(
                    AssemblyInstrumentationOutcome.Unsupported,
                    originalMvid,
                    null,
                    UnsupportedReason: $"Mixed-mode assembly '{Path.GetFileName(assemblyPath)}' is not supported.");
            }

            if (TargetsNetFramework(module))
            {
                return new AssemblyInstrumentationResult(
                    AssemblyInstrumentationOutcome.Unsupported,
                    originalMvid,
                    null,
                    UnsupportedReason: $"'.NET Framework' assembly '{Path.GetFileName(assemblyPath)}' requires run-level collector fallback.");
            }

            var allTypes = EnumerateAllTypes(module.Types).ToList();
            var hasSymbols = TryHydratePortableSymbols(assemblyPath, pdbPath, hasStandalonePdb, allTypes, out var symbolFailureReason);
            if (symbolFailureReason is not null)
            {
                return new AssemblyInstrumentationResult(
                    AssemblyInstrumentationOutcome.Unsupported,
                    originalMvid,
                    null,
                    UnsupportedReason: symbolFailureReason);
            }

            var testMethodsByType = new Dictionary<TypeDefinition, HashSet<MethodDefinition>>();
            var testClasses = new HashSet<TypeDefinition>();
            DiscoverTestTypesAndMethods(allTypes, testClasses, testMethodsByType);

            var assemblyExcluded = HasAttribute(module.Assembly.CustomAttributes, ExcludeFromCodeCoverageFullName)
                || HasAttribute(module.CustomAttributes, ExcludeFromCodeCoverageFullName);
            var excludedTypes = new HashSet<TypeDefinition>();
            var excludedMethods = new HashSet<MethodDefinition>();
            if (!assemblyExcluded)
            {
                CollectExclusions(allTypes, excludedTypes, excludedMethods);
            }

            bool IsDocumentEligible(string? rawUrl, TypeDefinition declaringType)
            {
                if (assemblyExcluded || string.IsNullOrWhiteSpace(rawUrl))
                {
                    return false;
                }

                string fullPath;
                try
                {
                    fullPath = PathNormalizer.GetFullPath(rawUrl);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return false;
                }

                if (!File.Exists(fullPath))
                {
                    return false;
                }

                if (sourceRoot is not null && !SourceFingerprinter.CoversPath(sourceRoot, fullPath))
                {
                    return false;
                }

                if (!includeAllWatchedSources)
                {
                    foreach (var excludedDir in excludedSourceDirectories)
                    {
                        if (IsUnderDirectory(fullPath, excludedDir))
                        {
                            return false;
                        }
                    }
                }
                else if (testClasses.Contains(GetRootType(declaringType)))
                {
                    // In single-project solutions, measure non-test types while keeping test classes themselves out of totals.
                    return false;
                }

                return true;
            }

            // Pre-scan sequence points across the module so multi-line sequence points never absorb lines
            // owned by inner lambdas, local functions, or sibling sequence points in the same file.
            var fileIndexByPath = new Dictionary<string, int>(PathComparer);
            var files = new List<string>();
            var startLinesByFile = new Dictionary<int, HashSet<int>>();
            var methodSpansByFile = new Dictionary<int, List<(MethodDefinition Method, int StartLine, int EndLine)>>();

            int GetOrAddFileIndex(string rawUrl)
            {
                var normalized = PathNormalizer.GetFullPath(rawUrl);
                if (!fileIndexByPath.TryGetValue(normalized, out var idx))
                {
                    idx = files.Count;
                    fileIndexByPath[normalized] = idx;
                    files.Add(normalized);
                    startLinesByFile[idx] = [];
                    methodSpansByFile[idx] = [];
                }

                return idx;
            }

            if (hasSymbols && !assemblyExcluded)
            {
                foreach (var type in allTypes)
                {
                    if (excludedTypes.Contains(type))
                    {
                        continue;
                    }

                    foreach (var method in type.Methods)
                    {
                        if (excludedMethods.Contains(method) || !method.HasBody || !method.DebugInformation.HasSequencePoints)
                        {
                            continue;
                        }

                        foreach (var sp in method.DebugInformation.SequencePoints)
                        {
                            if (sp.IsHidden || !IsDocumentEligible(sp.Document.Url, type))
                            {
                                continue;
                            }

                            var fileIdx = GetOrAddFileIndex(sp.Document.Url);
                            _ = startLinesByFile[fileIdx].Add(sp.StartLine);
                            methodSpansByFile[fileIdx].Add((method, sp.StartLine, sp.EndLine));
                        }
                    }
                }
            }

            IReadOnlyList<int> ExpandSequencePointLines(int fileIdx, MethodDefinition method, SequencePoint sp)
            {
                if (sp.EndLine <= sp.StartLine || sp.EndLine - sp.StartLine > 128)
                {
                    return [sp.StartLine];
                }

                // Do not expand across inner lambdas/local functions compiled as separate methods.
                foreach (var (otherMethod, otherStart, _) in methodSpansByFile[fileIdx])
                {
                    if (!ReferenceEquals(otherMethod, method) && otherStart >= sp.StartLine && otherStart <= sp.EndLine)
                    {
                        return [sp.StartLine];
                    }
                }

                var starts = startLinesByFile[fileIdx];
                var expanded = new List<int>(sp.EndLine - sp.StartLine + 1) { sp.StartLine };
                for (var line = sp.StartLine + 1; line <= sp.EndLine; line++)
                {
                    if (!starts.Contains(line))
                    {
                        expanded.Add(line);
                    }
                }

                return expanded;
            }

            var runtimeAsmName = System.Reflection.AssemblyName.GetAssemblyName(runtimeAssemblyPath);
            ProbeReferences? probes = null;
            ProbeReferences EnsureProbes() => probes ??= CreateProbeReferences(module, runtimeAsmName);

            FieldDefinition? moduleSlotField = null;
            TypeDefinition? synthesizedModuleType = null;
            FieldDefinition EnsureModuleSlotField()
            {
                if (moduleSlotField is not null)
                {
                    return moduleSlotField;
                }

                synthesizedModuleType = new TypeDefinition(
                    string.Empty,
                    "<PistonCoverageModule>",
                    Mono.Cecil.TypeAttributes.NotPublic | Mono.Cecil.TypeAttributes.Abstract
                    | Mono.Cecil.TypeAttributes.Sealed | Mono.Cecil.TypeAttributes.BeforeFieldInit,
                    module.TypeSystem.Object);
                moduleSlotField = new FieldDefinition(
                    "Slot",
                    Mono.Cecil.FieldAttributes.Assembly | Mono.Cecil.FieldAttributes.Static | Mono.Cecil.FieldAttributes.InitOnly,
                    module.TypeSystem.Int32);
                synthesizedModuleType.Fields.Add(moduleSlotField);
                module.Types.Add(synthesizedModuleType);
                return moduleSlotField;
            }

            var points = new List<ManifestPointEntry>();
            var branches = new List<ManifestBranchEntry>();
            var nextMethodIndex = 0;
            var wrappedTestMethods = 0;
            var wrappedLifecycleMethods = 0;

            foreach (var type in allTypes)
            {
                var typeTestMethods = testMethodsByType.GetValueOrDefault(type);
                var isTestType = testClasses.Contains(type);

                foreach (var method in type.Methods.ToArray())
                {
                    if (!method.HasBody)
                    {
                        continue;
                    }

                    var canInstrumentProbes = hasSymbols && !assemblyExcluded
                        && !excludedTypes.Contains(type) && !excludedMethods.Contains(method)
                        && method.DebugInformation.HasSequencePoints;
                    var isTestMethod = typeTestMethods?.Contains(method) == true && CanWrapScope(method);
                    var isLifecycleMethod = !isTestMethod && isTestType && IsWrappableLifecycleMethod(method);

                    if (!canInstrumentProbes && !isTestMethod && !isLifecycleMethod)
                    {
                        continue;
                    }

                    var modified = false;
                    if (canInstrumentProbes)
                    {
                        modified |= InstrumentMethodProbes(
                            module,
                            type,
                            method,
                            IsDocumentEligible,
                            GetOrAddFileIndex,
                            ExpandSequencePointLines,
                            EnsureProbes,
                            EnsureModuleSlotField,
                            points,
                            branches,
                            ref nextMethodIndex);
                    }

                    if (isTestMethod)
                    {
                        if (!modified)
                        {
                            method.Body.SimplifyMacros();
                        }

                        _ = WrapTestOrLifecycleMethod(module, type, method, EnsureProbes(), isTestMethod: true);
                        wrappedTestMethods++;
                        modified = true;
                    }
                    else if (isLifecycleMethod)
                    {
                        if (!modified)
                        {
                            method.Body.SimplifyMacros();
                        }

                        if (WrapTestOrLifecycleMethod(module, type, method, EnsureProbes(), isTestMethod: false))
                        {
                            wrappedLifecycleMethods++;
                            modified = true;
                        }
                        else if (!canInstrumentProbes)
                        {
                            method.Body.OptimizeMacros();
                        }
                    }

                    if (modified)
                    {
                        method.Body.OptimizeMacros();
                    }
                }
            }

            if (synthesizedModuleType is not null && moduleSlotField is not null)
            {
                EmitModuleRegistrationCctor(module, synthesizedModuleType, moduleSlotField, EnsureProbes(), originalMvid, points.Count, branches.Count);
            }

            var manifest = new ModuleCoverageManifest(
                ModuleCoverageManifest.CurrentFormatVersion,
                originalMvid,
                module.Assembly.Name.Name,
                files,
                nextMethodIndex,
                points,
                branches,
                wrappedTestMethods,
                wrappedLifecycleMethods);

            try
            {
                _ = Directory.CreateDirectory(entryDir);
                if (!manifest.HasInstrumentation)
                {
                    manifest.Save(manifestPath);
                    return new AssemblyInstrumentationResult(
                        AssemblyInstrumentationOutcome.Unchanged,
                        originalMvid,
                        manifest);
                }

                WriteInstrumentedModuleAtomically(module, hasSymbols, cachedDllPath, cachedPdbPath);
                manifest.Save(manifestPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another process may have published this immutable MVID entry concurrently.
                if (TryLoadCachedResult(originalMvid, manifestPath, cachedDllPath, cachedPdbPath) is { } concurrentHit)
                {
                    return concurrentHit;
                }

                return new AssemblyInstrumentationResult(
                    AssemblyInstrumentationOutcome.Unsupported,
                    originalMvid,
                    null,
                    UnsupportedReason: $"Cannot write instrumented cache entry for '{Path.GetFileName(assemblyPath)}': {ex.Message}");
            }

            return new AssemblyInstrumentationResult(
                AssemblyInstrumentationOutcome.Instrumented,
                originalMvid,
                manifest,
                cachedDllPath,
                hasSymbols ? cachedPdbPath : null);
        }
    }

    private static bool InstrumentMethodProbes(
        ModuleDefinition module,
        TypeDefinition declaringType,
        MethodDefinition method,
        Func<string?, TypeDefinition, bool> isDocumentEligible,
        Func<string, int> getOrAddFileIndex,
        Func<int, MethodDefinition, SequencePoint, IReadOnlyList<int>> expandLines,
        Func<ProbeReferences> getProbes,
        Func<FieldDefinition> getSlotField,
        List<ManifestPointEntry> manifestPoints,
        List<ManifestBranchEntry> manifestBranches,
        ref int nextMethodIndex)
    {
        var instructionsByOffset = new Dictionary<int, Instruction>(method.Body.Instructions.Count);
        foreach (var instruction in method.Body.Instructions)
        {
            instructionsByOffset[instruction.Offset] = instruction;
        }

        var boundSequencePoints = new List<(SequencePoint Point, Instruction Instruction, bool Eligible)>(
            method.DebugInformation.SequencePoints.Count);
        var anyEligible = false;
        foreach (var sp in method.DebugInformation.SequencePoints)
        {
            if (!instructionsByOffset.TryGetValue(sp.Offset, out var target))
            {
                continue;
            }

            var eligible = !sp.IsHidden && isDocumentEligible(sp.Document.Url, declaringType);
            anyEligible |= eligible;
            boundSequencePoints.Add((sp, target, eligible));
        }

        if (!anyEligible)
        {
            return false;
        }

        var spByInstruction = new Dictionary<Instruction, List<(SequencePoint Point, bool Eligible)>>();
        foreach (var (sp, instr, eligible) in boundSequencePoints)
        {
            if (!spByInstruction.TryGetValue(instr, out var list))
            {
                spByInstruction[instr] = list = [];
            }

            list.Add((sp, eligible));
        }

        var methodIndex = nextMethodIndex++;
        method.Body.SimplifyMacros();
        method.Body.InitLocals = true;

        var probes = getProbes();
        var slotField = getSlotField();
        var byteArrayType = new ArrayType(module.TypeSystem.Byte);
        var ptsVar = new VariableDefinition(byteArrayType);
        method.Body.Variables.Add(ptsVar);

        // Identify exception handler blocks (such as synthesized using/lock finally blocks or async MoveNext
        // outer catch blocks) that contain zero visible sequence points so their compiler-generated null/state
        // branches are not counted as user branches.
        var hiddenOnlyHandlers = ComputeHiddenOnlyHandlerRanges(method.Body, spByInstruction);

        // Scan original instruction order to pair user conditional branches with the active visible sequence point,
        // looking through Debug-mode 0xFEEFEE step-over markers while filtering async/iterator/using compiler branches.
        var originalInstructions = method.Body.Instructions.ToArray();
        var plannedBranches = new List<PlannedBranch>();
        SequencePoint? lastVisibleSp = null;
        var lastVisibleEligible = false;
        var inHiddenSpan = false;
        var hiddenSpanIsCompilerPlumbing = false;

        for (var idx = 0; idx < originalInstructions.Length; idx++)
        {
            var instr = originalInstructions[idx];
            if (spByInstruction.TryGetValue(instr, out var spList))
            {
                var last = spList[^1];
                if (last.Point.IsHidden)
                {
                    inHiddenSpan = true;
                    hiddenSpanIsCompilerPlumbing = false;
                }
                else
                {
                    inHiddenSpan = false;
                    hiddenSpanIsCompilerPlumbing = false;
                    lastVisibleSp = last.Point;
                    lastVisibleEligible = last.Eligible;
                }
            }

            if (inHiddenSpan && IsCompilerPlumbingInstruction(instr))
            {
                hiddenSpanIsCompilerPlumbing = true;
            }

            if (!lastVisibleEligible || lastVisibleSp is null
                || (inHiddenSpan && hiddenSpanIsCompilerPlumbing)
                || IsInsideHandlerRange(idx, hiddenOnlyHandlers)
                || instr.OpCode.FlowControl != FlowControl.Cond_Branch)
            {
                continue;
            }

            if (instr.Operand is Instruction branchTarget && instr.Next is { } fallthrough && !ReferenceEquals(branchTarget, fallthrough))
            {
                var fileIdx = getOrAddFileIndex(lastVisibleSp.Document.Url);
                var takenEdge = manifestBranches.Count;
                manifestBranches.Add(new ManifestBranchEntry(fileIdx, methodIndex, lastVisibleSp.StartLine));
                var fallthroughEdge = manifestBranches.Count;
                manifestBranches.Add(new ManifestBranchEntry(fileIdx, methodIndex, lastVisibleSp.StartLine));
                plannedBranches.Add(new PlannedBranch(instr, branchTarget, fallthrough, takenEdge, fallthroughEdge, null, null));
            }
            else if (instr.OpCode == OpCodes.Switch && instr.Operand is Instruction[] switchTargets && instr.Next is { } switchFallthrough)
            {
                var distinctTargets = new List<Instruction> { switchFallthrough };
                foreach (var candidate in switchTargets)
                {
                    if (!distinctTargets.Contains(candidate))
                    {
                        distinctTargets.Add(candidate);
                    }
                }

                if (distinctTargets.Count >= 2)
                {
                    var fileIdx = getOrAddFileIndex(lastVisibleSp.Document.Url);
                    var armEdges = new int[distinctTargets.Count];
                    for (var i = 0; i < distinctTargets.Count; i++)
                    {
                        armEdges[i] = manifestBranches.Count;
                        manifestBranches.Add(new ManifestBranchEntry(fileIdx, methodIndex, lastVisibleSp.StartLine));
                    }

                    plannedBranches.Add(new PlannedBranch(instr, null, switchFallthrough, 0, 0, distinctTargets, armEdges));
                }
            }
        }

        VariableDefinition? brsVar = null;
        if (plannedBranches.Count > 0)
        {
            brsVar = new VariableDefinition(byteArrayType);
            method.Body.Variables.Add(brsVar);
        }

        var processor = method.Body.GetILProcessor();
        var branchRedirects = new Dictionary<Instruction, Instruction>();
        var deferredRedirects = new List<(Instruction JumpInstruction, Instruction OriginalTarget)>();
        var deferredSwitches = new List<(Instruction SwitchInstruction, Instruction[] Stubs)>();

        // 1. Expand conditional branches inline inside their existing EH regions, preserving exact CIL opcodes.
        foreach (var branch in plannedBranches)
        {
            if (branch.SwitchArms is null)
            {
                // Original: <condOp> originalTarget; <fallthrough>
                // Expanded:
                //   <condOp> takenStub
                //   mark fallthroughEdge
                //   br fallthrough (unresolved original instruction)
                //   takenStub: mark takenEdge
                //   br originalTarget (resolved after sequence-point insertion)
                var takenMarkStart = processor.Create(OpCodes.Ldloc, brsVar!);
                var replacementCond = processor.Create(branch.Instruction.OpCode, takenMarkStart);
                branchRedirects[branch.Instruction] = replacementCond;

                processor.InsertBefore(branch.Instruction, replacementCond);
                EmitMarkAfter(processor, replacementCond, brsVar!, branch.FallthroughEdge, out var fallthroughMarkEnd);
                var jumpToFallthrough = processor.Create(OpCodes.Br, branch.FallthroughInstruction);
                processor.InsertAfter(fallthroughMarkEnd, jumpToFallthrough);
                deferredRedirects.Add((jumpToFallthrough, branch.FallthroughInstruction));

                processor.InsertAfter(jumpToFallthrough, takenMarkStart);
                var takenIdx = processor.Create(OpCodes.Ldc_I4, branch.TakenEdge);
                var takenVal = processor.Create(OpCodes.Ldc_I4_1);
                var takenStore = processor.Create(OpCodes.Stelem_I1);
                var jumpToTarget = processor.Create(OpCodes.Br, branch.SingleTarget!);
                processor.InsertAfter(takenMarkStart, takenIdx);
                processor.InsertAfter(takenIdx, takenVal);
                processor.InsertAfter(takenVal, takenStore);
                processor.InsertAfter(takenStore, jumpToTarget);
                deferredRedirects.Add((jumpToTarget, branch.SingleTarget!));

                processor.Remove(branch.Instruction);
            }
            else
            {
                var distinctArms = branch.SwitchArms;
                var armEdges = branch.SwitchEdges!;
                var origTargets = (Instruction[])branch.Instruction.Operand;

                var armMarkStarts = new Instruction[distinctArms.Count];
                for (var i = 0; i < distinctArms.Count; i++)
                {
                    armMarkStarts[i] = processor.Create(OpCodes.Ldloc, brsVar!);
                }

                var mappedSwitchTargets = new Instruction[origTargets.Length];
                for (var i = 0; i < origTargets.Length; i++)
                {
                    var armIndex = distinctArms.IndexOf(origTargets[i]);
                    mappedSwitchTargets[i] = armMarkStarts[armIndex];
                }

                var replacementSwitch = processor.Create(OpCodes.Switch, mappedSwitchTargets);
                branchRedirects[branch.Instruction] = replacementSwitch;
                processor.InsertBefore(branch.Instruction, replacementSwitch);
                deferredSwitches.Add((replacementSwitch, mappedSwitchTargets));

                // Immediately after switch is default fallthrough (distinctArms[0]).
                var cursor = replacementSwitch;
                for (var i = 0; i < distinctArms.Count; i++)
                {
                    var start = armMarkStarts[i];
                    processor.InsertAfter(cursor, start);
                    var idxInstr = processor.Create(OpCodes.Ldc_I4, armEdges[i]);
                    var valInstr = processor.Create(OpCodes.Ldc_I4_1);
                    var storeInstr = processor.Create(OpCodes.Stelem_I1);
                    var jumpInstr = processor.Create(OpCodes.Br, distinctArms[i]);
                    processor.InsertAfter(start, idxInstr);
                    processor.InsertAfter(idxInstr, valInstr);
                    processor.InsertAfter(valInstr, storeInstr);
                    processor.InsertAfter(storeInstr, jumpInstr);
                    deferredRedirects.Add((jumpInstr, distinctArms[i]));
                    cursor = jumpInstr;
                }

                processor.Remove(branch.Instruction);
            }
        }

        // 2. Insert sequence-point byte stores before each eligible statement anchor (respecting CIL prefixes).
        var spRedirects = new Dictionary<Instruction, Instruction>();
        var newlyGenerated = new HashSet<Instruction>();
        foreach (var (jump, _) in deferredRedirects)
        {
            _ = newlyGenerated.Add(jump);
        }

        foreach (var (sw, _) in deferredSwitches)
        {
            _ = newlyGenerated.Add(sw);
        }

        foreach (var group in boundSequencePoints.Where(entry => entry.Eligible).GroupBy(entry => entry.Instruction))
        {
            var effectiveInstruction = branchRedirects.GetValueOrDefault(group.Key, group.Key);
            var anchor = FindPrefixHead(effectiveInstruction);

            foreach (var entry in group.DistinctBy(item => (item.Point.Document.Url, item.Point.StartLine, item.Point.EndLine)))
            {
                var fileIdx = getOrAddFileIndex(entry.Point.Document.Url);
                var coveredLines = expandLines(fileIdx, method, entry.Point);
                var pointId = manifestPoints.Count;
                manifestPoints.Add(new ManifestPointEntry(fileIdx, methodIndex, coveredLines));

                var loadBuf = processor.Create(OpCodes.Ldloc, ptsVar);
                if (!spRedirects.ContainsKey(anchor))
                {
                    spRedirects[anchor] = loadBuf;
                }

                if (!ReferenceEquals(anchor, group.Key) && !spRedirects.ContainsKey(group.Key))
                {
                    spRedirects[group.Key] = loadBuf;
                }

                processor.InsertBefore(anchor, loadBuf);
                processor.InsertBefore(anchor, processor.Create(OpCodes.Ldc_I4, pointId));
                processor.InsertBefore(anchor, processor.Create(OpCodes.Ldc_I4_1));
                processor.InsertBefore(anchor, processor.Create(OpCodes.Stelem_I1));
            }
        }

        Instruction ResolveTarget(Instruction target)
        {
            var current = target;
            for (var step = 0; step < 4; step++)
            {
                if (branchRedirects.TryGetValue(current, out var nextBranch) && !ReferenceEquals(nextBranch, current))
                {
                    current = nextBranch;
                    continue;
                }

                var prefixHead = FindPrefixHeadIfStillLinked(current);
                if (spRedirects.TryGetValue(prefixHead, out var nextSp) && !ReferenceEquals(nextSp, current))
                {
                    current = nextSp;
                    continue;
                }

                if (spRedirects.TryGetValue(current, out var directSp) && !ReferenceEquals(directSp, current))
                {
                    current = directSp;
                    continue;
                }

                break;
            }

            return current;
        }

        // 3. Redirect existing instructions, deferred jump targets, EH boundaries, and debug sequence points.
        foreach (var instr in method.Body.Instructions)
        {
            if (newlyGenerated.Contains(instr))
            {
                continue;
            }

            if (instr.Operand is Instruction singleTarget)
            {
                instr.Operand = ResolveTarget(singleTarget);
            }
            else if (instr.Operand is Instruction[] multiTargets)
            {
                for (var i = 0; i < multiTargets.Length; i++)
                {
                    multiTargets[i] = ResolveTarget(multiTargets[i]);
                }
            }
        }

        foreach (var (jumpInstr, origTarget) in deferredRedirects)
        {
            jumpInstr.Operand = ResolveTarget(origTarget);
        }

        foreach (var handler in method.Body.ExceptionHandlers)
        {
            if (handler.TryStart is not null)
            {
                handler.TryStart = ResolveTarget(handler.TryStart);
            }

            if (handler.TryEnd is not null)
            {
                handler.TryEnd = ResolveTarget(handler.TryEnd);
            }

            if (handler.HandlerStart is not null)
            {
                handler.HandlerStart = ResolveTarget(handler.HandlerStart);
            }

            if (handler.HandlerEnd is not null)
            {
                handler.HandlerEnd = ResolveTarget(handler.HandlerEnd);
            }

            if (handler.FilterStart is not null)
            {
                handler.FilterStart = ResolveTarget(handler.FilterStart);
            }
        }

        method.DebugInformation.SequencePoints.Clear();
        foreach (var (sp, origInstr, _) in boundSequencePoints)
        {
            var mappedInstr = ResolveTarget(origInstr);
            method.DebugInformation.SequencePoints.Add(new SequencePoint(mappedInstr, sp.Document)
            {
                StartLine = sp.StartLine,
                StartColumn = sp.StartColumn,
                EndLine = sp.EndLine,
                EndColumn = sp.EndColumn,
            });
        }

        // 4. Prepend method prologue to load buffer(s) once per method entry (not redirected by loop back-edges).
        var firstBodyInstruction = method.Body.Instructions[0];
        processor.InsertBefore(firstBodyInstruction, processor.Create(OpCodes.Ldsfld, slotField));
        processor.InsertBefore(firstBodyInstruction, processor.Create(OpCodes.Call, probes.GetPoints));
        processor.InsertBefore(firstBodyInstruction, processor.Create(OpCodes.Stloc, ptsVar));
        if (brsVar is not null)
        {
            processor.InsertBefore(firstBodyInstruction, processor.Create(OpCodes.Ldsfld, slotField));
            processor.InsertBefore(firstBodyInstruction, processor.Create(OpCodes.Call, probes.GetBranches));
            processor.InsertBefore(firstBodyInstruction, processor.Create(OpCodes.Stloc, brsVar));
        }

        return true;
    }

    private static bool WrapTestOrLifecycleMethod(
        ModuleDefinition module,
        TypeDefinition declaringType,
        MethodDefinition method,
        ProbeReferences probes,
        bool isTestMethod)
    {
        Instruction? bodyStart;
        if (method.IsConstructor && !method.IsStatic)
        {
            var chainedCtorCall = method.Body.Instructions.FirstOrDefault(instr =>
                instr.OpCode == OpCodes.Call
                && instr.Operand is MethodReference calledConstructor
                && calledConstructor.Name == ".ctor"
                && (calledConstructor.DeclaringType.GetElementType().FullName == declaringType.FullName
                    || calledConstructor.DeclaringType.FullName == declaringType.BaseType?.FullName));
            if (chainedCtorCall?.Next is not { } afterBaseCtor)
            {
                return false;
            }

            // Skip wrapping trivial constructors that only execute base..ctor() and return.
            if (IsOnlyNopsAndRet(afterBaseCtor))
            {
                return false;
            }

            bodyStart = afterBaseCtor;
        }
        else
        {
            bodyStart = method.Body.Instructions.FirstOrDefault();
            if (bodyStart is null)
            {
                return false;
            }
        }

        var boundSequencePoints = CaptureSequencePointsByInstruction(method);

        method.Body.InitLocals = true;
        var prevScopeVar = new VariableDefinition(module.TypeSystem.Object);
        method.Body.Variables.Add(prevScopeVar);

        var isVoid = method.ReturnType.MetadataType == MetadataType.Void;
        VariableDefinition? returnVar = null;
        if (!isVoid)
        {
            returnVar = new VariableDefinition(method.ReturnType);
            method.Body.Variables.Add(returnVar);
        }

        var processor = method.Body.GetILProcessor();
        var classKey = FormatRuntimeClassKey(declaringType);

        if (isTestMethod)
        {
            if (!method.IsStatic && !declaringType.IsValueType)
            {
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Ldarg_0));
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Ldstr, classKey));
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Ldstr, method.Name));
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Call, probes.EnterInstanceTest));
            }
            else
            {
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Ldstr, classKey + "." + method.Name));
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Call, probes.EnterTest));
            }
        }
        else
        {
            if (!method.IsStatic && !declaringType.IsValueType)
            {
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Ldarg_0));
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Ldstr, classKey));
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Call, probes.EnterInstanceClass));
            }
            else
            {
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Ldstr, classKey));
                processor.InsertBefore(bodyStart, processor.Create(OpCodes.Call, probes.EnterClass));
            }
        }

        processor.InsertBefore(bodyStart, processor.Create(OpCodes.Stloc, prevScopeVar));

        var finallyStart = processor.Create(OpCodes.Ldloc, prevScopeVar);
        var callRestore = processor.Create(OpCodes.Call, probes.Restore);
        var endFinally = processor.Create(OpCodes.Endfinally);
        var exitInstruction = isVoid
            ? processor.Create(OpCodes.Ret)
            : processor.Create(OpCodes.Ldloc, returnVar!);

        // Rewrite all ret instructions inside the protected region [bodyStart .. end] to leave exitInstruction.
        var inProtectedRegion = false;
        var current = method.Body.Instructions.Count > 0 ? method.Body.Instructions[0] : null;
        var retsToReplace = new List<Instruction>();
        while (current is not null)
        {
            if (ReferenceEquals(current, bodyStart))
            {
                inProtectedRegion = true;
            }

            if (inProtectedRegion && current.OpCode == OpCodes.Ret)
            {
                retsToReplace.Add(current);
            }

            current = current.Next;
        }

        foreach (var retInstr in retsToReplace)
        {
            if (isVoid)
            {
                var leave = processor.Create(OpCodes.Leave, exitInstruction);
                RedirectInstructionReferences(method.Body, boundSequencePoints, retInstr, leave);
                processor.Replace(retInstr, leave);
            }
            else
            {
                var storeRet = processor.Create(OpCodes.Stloc, returnVar!);
                var leave = processor.Create(OpCodes.Leave, exitInstruction);
                RedirectInstructionReferences(method.Body, boundSequencePoints, retInstr, storeRet);
                processor.Replace(retInstr, storeRet);
                processor.InsertAfter(storeRet, leave);
            }
        }

        // Any existing ExceptionHandler whose TryEnd/HandlerEnd was null (end of method) now ends at finallyStart.
        foreach (var existingHandler in method.Body.ExceptionHandlers)
        {
            existingHandler.TryEnd ??= finallyStart;
            existingHandler.HandlerEnd ??= finallyStart;
        }

        processor.Append(finallyStart);
        processor.Append(callRestore);
        processor.Append(endFinally);
        processor.Append(exitInstruction);
        if (!isVoid)
        {
            processor.Append(processor.Create(OpCodes.Ret));
        }

        method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = bodyStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = exitInstruction,
        });

        RestoreSequencePoints(method, boundSequencePoints);

        return true;
    }

    private static List<(SequencePoint Point, Instruction Instruction)> CaptureSequencePointsByInstruction(MethodDefinition method)
    {
        if (!method.DebugInformation.HasSequencePoints)
        {
            return [];
        }

        // Compute current offsets so SequencePoint.Offset binds accurately even if InstrumentMethodProbes ran first.
        var offset = 0;
        var byOffset = new Dictionary<int, Instruction>(method.Body.Instructions.Count);
        foreach (var instr in method.Body.Instructions)
        {
            instr.Offset = offset;
            byOffset[offset] = instr;
            offset += instr.GetSize();
        }

        var result = new List<(SequencePoint, Instruction)>(method.DebugInformation.SequencePoints.Count);
        foreach (var sp in method.DebugInformation.SequencePoints)
        {
            if (byOffset.TryGetValue(sp.Offset, out var instr))
            {
                result.Add((sp, instr));
            }
        }

        return result;
    }

    private static void RestoreSequencePoints(
        MethodDefinition method,
        List<(SequencePoint Point, Instruction Instruction)> boundSequencePoints)
    {
        if (boundSequencePoints.Count == 0)
        {
            return;
        }

        method.DebugInformation.SequencePoints.Clear();
        foreach (var (sp, instr) in boundSequencePoints)
        {
            method.DebugInformation.SequencePoints.Add(new SequencePoint(instr, sp.Document)
            {
                StartLine = sp.StartLine,
                StartColumn = sp.StartColumn,
                EndLine = sp.EndLine,
                EndColumn = sp.EndColumn,
            });
        }
    }

    private static void RedirectInstructionReferences(
        MethodBody body,
        List<(SequencePoint Point, Instruction Instruction)> boundSequencePoints,
        Instruction oldTarget,
        Instruction newTarget)
    {
        foreach (var instr in body.Instructions)
        {
            if (ReferenceEquals(instr.Operand, oldTarget))
            {
                instr.Operand = newTarget;
            }
            else if (instr.Operand is Instruction[] targets)
            {
                for (var i = 0; i < targets.Length; i++)
                {
                    if (ReferenceEquals(targets[i], oldTarget))
                    {
                        targets[i] = newTarget;
                    }
                }
            }
        }

        foreach (var handler in body.ExceptionHandlers)
        {
            if (ReferenceEquals(handler.TryStart, oldTarget))
            {
                handler.TryStart = newTarget;
            }

            if (ReferenceEquals(handler.TryEnd, oldTarget))
            {
                handler.TryEnd = newTarget;
            }

            if (ReferenceEquals(handler.HandlerStart, oldTarget))
            {
                handler.HandlerStart = newTarget;
            }

            if (ReferenceEquals(handler.HandlerEnd, oldTarget))
            {
                handler.HandlerEnd = newTarget;
            }

            if (ReferenceEquals(handler.FilterStart, oldTarget))
            {
                handler.FilterStart = newTarget;
            }
        }

        for (var i = 0; i < boundSequencePoints.Count; i++)
        {
            if (ReferenceEquals(boundSequencePoints[i].Instruction, oldTarget))
            {
                boundSequencePoints[i] = (boundSequencePoints[i].Point, newTarget);
            }
        }
    }

    private static void EmitModuleRegistrationCctor(
        ModuleDefinition module,
        TypeDefinition moduleType,
        FieldDefinition slotField,
        ProbeReferences probes,
        Guid originalMvid,
        int pointCount,
        int branchCount)
    {
        var cctor = new MethodDefinition(
            ".cctor",
            Mono.Cecil.MethodAttributes.Private | Mono.Cecil.MethodAttributes.HideBySig
            | Mono.Cecil.MethodAttributes.SpecialName | Mono.Cecil.MethodAttributes.RTSpecialName
            | Mono.Cecil.MethodAttributes.Static,
            module.TypeSystem.Void);
        var il = cctor.Body.GetILProcessor();
        il.Append(il.Create(OpCodes.Ldstr, originalMvid.ToString("D")));
        il.Append(il.Create(OpCodes.Ldc_I4, pointCount));
        il.Append(il.Create(OpCodes.Ldc_I4, branchCount));
        il.Append(il.Create(OpCodes.Call, probes.RegisterModule));
        il.Append(il.Create(OpCodes.Stsfld, slotField));
        il.Append(il.Create(OpCodes.Ret));
        moduleType.Methods.Add(cctor);
    }

    private static ProbeReferences CreateProbeReferences(ModuleDefinition module, System.Reflection.AssemblyName runtimeAsmName)
    {
        var asmRef = module.AssemblyReferences.FirstOrDefault(r =>
            string.Equals(r.Name, runtimeAsmName.Name, StringComparison.Ordinal));
        if (asmRef is null)
        {
            asmRef = new AssemblyNameReference(runtimeAsmName.Name!, runtimeAsmName.Version ?? new Version(1, 0, 0, 0));
            module.AssemblyReferences.Add(asmRef);
        }

        var probeType = new TypeReference("Piston.CoverageRuntime", "CoverageProbe", module, asmRef);
        var byteArray = new ArrayType(module.TypeSystem.Byte);

        var registerModule = new MethodReference("RegisterModule", module.TypeSystem.Int32, probeType) { HasThis = false };
        registerModule.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        registerModule.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        registerModule.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var getPoints = new MethodReference("GetPoints", byteArray, probeType) { HasThis = false };
        getPoints.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var getBranches = new MethodReference("GetBranches", byteArray, probeType) { HasThis = false };
        getBranches.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var enterTest = new MethodReference("EnterTest", module.TypeSystem.Object, probeType) { HasThis = false };
        enterTest.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        var enterInstanceTest = new MethodReference("EnterInstanceTest", module.TypeSystem.Object, probeType) { HasThis = false };
        enterInstanceTest.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
        enterInstanceTest.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        enterInstanceTest.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        var enterClass = new MethodReference("EnterClass", module.TypeSystem.Object, probeType) { HasThis = false };
        enterClass.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        var enterInstanceClass = new MethodReference("EnterInstanceClass", module.TypeSystem.Object, probeType) { HasThis = false };
        enterInstanceClass.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
        enterInstanceClass.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        var restore = new MethodReference("Restore", module.TypeSystem.Void, probeType) { HasThis = false };
        restore.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));

        return new ProbeReferences(
            registerModule,
            getPoints,
            getBranches,
            enterTest,
            enterInstanceTest,
            enterClass,
            enterInstanceClass,
            restore);
    }

    private static void WriteInstrumentedModuleAtomically(
        ModuleDefinition module,
        bool hasSymbols,
        string dllPath,
        string pdbPath)
    {
        var tempId = Guid.NewGuid().ToString("N");
        var tempDll = dllPath + "." + tempId + ".tmp";
        var tempPdb = pdbPath + "." + tempId + ".tmp";
        try
        {
            using (var dllStream = new FileStream(tempDll, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                if (hasSymbols)
                {
                    using var pdbStream = new FileStream(tempPdb, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
                    module.Write(dllStream, new WriterParameters
                    {
                        WriteSymbols = true,
                        SymbolWriterProvider = new PortablePdbWriterProvider(),
                        SymbolStream = pdbStream,
                    });
                }
                else
                {
                    module.Write(dllStream);
                }
            }

            if (hasSymbols)
            {
                File.Move(tempPdb, pdbPath, overwrite: true);
            }

            File.Move(tempDll, dllPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempDll))
            {
                try { File.Delete(tempDll); } catch (IOException) { }
            }

            if (File.Exists(tempPdb))
            {
                try { File.Delete(tempPdb); } catch (IOException) { }
            }
        }
    }

    private static void EmitMarkAfter(
        ILProcessor processor,
        Instruction after,
        VariableDefinition bufferVar,
        int index,
        out Instruction lastInserted)
    {
        var ldloc = processor.Create(OpCodes.Ldloc, bufferVar);
        var ldcIdx = processor.Create(OpCodes.Ldc_I4, index);
        var ldcOne = processor.Create(OpCodes.Ldc_I4_1);
        var store = processor.Create(OpCodes.Stelem_I1);
        processor.InsertAfter(after, ldloc);
        processor.InsertAfter(ldloc, ldcIdx);
        processor.InsertAfter(ldcIdx, ldcOne);
        processor.InsertAfter(ldcOne, store);
        lastInserted = store;
    }

    private static List<(int StartIndex, int EndIndexExclusive)> ComputeHiddenOnlyHandlerRanges(
        MethodBody body,
        Dictionary<Instruction, List<(SequencePoint Point, bool Eligible)>> spByInstruction)
    {
        if (!body.HasExceptionHandlers)
        {
            return [];
        }

        var indexByInstruction = new Dictionary<Instruction, int>(body.Instructions.Count);
        for (var i = 0; i < body.Instructions.Count; i++)
        {
            indexByInstruction[body.Instructions[i]] = i;
        }

        var ranges = new List<(int, int)>();
        foreach (var handler in body.ExceptionHandlers)
        {
            if (handler.HandlerStart is null || !indexByInstruction.TryGetValue(handler.HandlerStart, out var startIdx))
            {
                continue;
            }

            var endIdx = handler.HandlerEnd is not null && indexByInstruction.TryGetValue(handler.HandlerEnd, out var resolvedEnd)
                ? resolvedEnd
                : body.Instructions.Count;
            var hasVisible = false;
            for (var i = startIdx; i < endIdx; i++)
            {
                if (spByInstruction.TryGetValue(body.Instructions[i], out var list) && list.Any(item => !item.Point.IsHidden))
                {
                    hasVisible = true;
                    break;
                }
            }

            if (!hasVisible)
            {
                ranges.Add((startIdx, endIdx));
            }
        }

        return ranges;
    }

    private static bool IsInsideHandlerRange(int instructionIndex, List<(int StartIndex, int EndIndexExclusive)> ranges)
    {
        foreach (var (start, end) in ranges)
        {
            if (instructionIndex >= start && instructionIndex < end)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCompilerPlumbingInstruction(Instruction instruction) =>
        (instruction.Operand is FieldReference field && field.Name.StartsWith("<>", StringComparison.Ordinal))
        || (instruction.Operand is MethodReference method
            && (string.Equals(method.Name, "get_IsCompleted", StringComparison.Ordinal)
                || string.Equals(method.Name, "Dispose", StringComparison.Ordinal)
                || string.Equals(method.Name, "DisposeAsync", StringComparison.Ordinal)));

    private static Instruction FindPrefixHead(Instruction instruction)
    {
        var current = instruction;
        while (current.Previous is { } prev && prev.OpCode.OpCodeType == OpCodeType.Prefix)
        {
            current = prev;
        }

        return current;
    }

    private static Instruction FindPrefixHeadIfStillLinked(Instruction instruction)
    {
        var current = instruction;
        var steps = 0;
        while (steps++ < 8 && current.Previous is { } prev && prev.OpCode.OpCodeType == OpCodeType.Prefix)
        {
            current = prev;
        }

        return current;
    }

    private static bool IsOnlyNopsAndRet(Instruction start)
    {
        var cursor = start;
        while (cursor is not null)
        {
            if (cursor.OpCode == OpCodes.Nop)
            {
                cursor = cursor.Next;
                continue;
            }

            return cursor.OpCode == OpCodes.Ret && cursor.Next is null;
        }

        return true;
    }

    private static bool CanWrapScope(MethodDefinition method) =>
        method.HasBody
        && !method.ReturnType.IsByReference
        && !HasTailCalls(method.Body);

    private static bool HasTailCalls(MethodBody body)
    {
        foreach (var instr in body.Instructions)
        {
            if (instr.OpCode == OpCodes.Tail)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWrappableLifecycleMethod(MethodDefinition method)
    {
        if (!CanWrapScope(method))
        {
            return false;
        }

        if (method.IsConstructor && !method.IsStatic)
        {
            return true;
        }

        if (LifecycleMethodNames.Contains(method.Name))
        {
            return true;
        }

        foreach (var attr in method.CustomAttributes)
        {
            if (LifecycleAttributeNames.Contains(attr.AttributeType.FullName))
            {
                return true;
            }
        }

        return false;
    }

    private static void DiscoverTestTypesAndMethods(
        IReadOnlyList<TypeDefinition> allTypes,
        HashSet<TypeDefinition> testClasses,
        Dictionary<TypeDefinition, HashSet<MethodDefinition>> testMethodsByType)
    {
        var attrCache = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var type in allTypes)
        {
            if (type.IsInterface || type.IsEnum || IsCompilerGeneratedType(type))
            {
                continue;
            }

            var hasLifecycle = type.Interfaces.Any(iface =>
                string.Equals(iface.InterfaceType.FullName, "Xunit.IAsyncLifetime", StringComparison.Ordinal));
            HashSet<MethodDefinition>? methods = null;
            foreach (var method in type.Methods)
            {
                if (IsTestMethod(method, attrCache))
                {
                    methods ??= [];
                    _ = methods.Add(method);
                }
                else if (method.HasCustomAttributes
                    && method.CustomAttributes.Any(a => LifecycleAttributeNames.Contains(a.AttributeType.FullName)))
                {
                    hasLifecycle = true;
                }
            }

            if (methods is not null)
            {
                testMethodsByType[type] = methods;
                _ = testClasses.Add(type);
            }
            else if (hasLifecycle)
            {
                _ = testClasses.Add(type);
            }
        }

        // Propagate test-class status up and down inheritance chains inside this module.
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var type in allTypes)
            {
                if (type.IsInterface || type.IsEnum || IsCompilerGeneratedType(type) || type.BaseType is null)
                {
                    continue;
                }

                TypeDefinition? resolvedBase = null;
                try
                {
                    resolvedBase = type.BaseType.Resolve();
                }
                catch
                {
                    // External base types outside search paths need not resolve.
                }

                if (resolvedBase is null || resolvedBase.FullName == "System.Object")
                {
                    continue;
                }

                if (testClasses.Contains(type) && resolvedBase.Module == type.Module && testClasses.Add(resolvedBase))
                {
                    changed = true;
                }
                else if (testClasses.Contains(resolvedBase) && testClasses.Add(type))
                {
                    changed = true;
                }
            }
        }
    }

    private static bool IsTestMethod(MethodDefinition method, Dictionary<string, bool> attrCache)
    {
        if (!method.HasCustomAttributes || method.IsConstructor)
        {
            return false;
        }

        foreach (var attr in method.CustomAttributes)
        {
            if (LifecycleAttributeNames.Contains(attr.AttributeType.FullName))
            {
                return false;
            }
        }

        foreach (var attr in method.CustomAttributes)
        {
            if (IsTestAttribute(attr.AttributeType, attrCache))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTestAttribute(TypeReference attributeType, Dictionary<string, bool> attrCache)
    {
        var fullName = attributeType.FullName;
        if (DirectTestAttributeNames.Contains(fullName))
        {
            return true;
        }

        if (attrCache.TryGetValue(fullName, out var cached))
        {
            return cached;
        }

        var result = false;
        try
        {
            var current = attributeType.Resolve()?.BaseType;
            var depth = 0;
            while (current is not null && depth++ < 8)
            {
                if (BaseTestAttributeNames.Contains(current.FullName))
                {
                    result = true;
                    break;
                }

                current = current.Resolve()?.BaseType;
            }
        }
        catch
        {
            result = false;
        }

        attrCache[fullName] = result;
        return result;
    }

    private static void CollectExclusions(
        IReadOnlyList<TypeDefinition> allTypes,
        HashSet<TypeDefinition> excludedTypes,
        HashSet<MethodDefinition> excludedMethods)
    {
        foreach (var type in allTypes)
        {
            if (HasAttribute(type.CustomAttributes, ExcludeFromCodeCoverageFullName)
                || (type.DeclaringType is { } parent && excludedTypes.Contains(parent)))
            {
                _ = excludedTypes.Add(type);
                continue;
            }

            foreach (var prop in type.Properties)
            {
                if (HasAttribute(prop.CustomAttributes, ExcludeFromCodeCoverageFullName))
                {
                    if (prop.GetMethod is not null)
                    {
                        _ = excludedMethods.Add(prop.GetMethod);
                    }

                    if (prop.SetMethod is not null)
                    {
                        _ = excludedMethods.Add(prop.SetMethod);
                    }

                    foreach (var other in prop.OtherMethods)
                    {
                        _ = excludedMethods.Add(other);
                    }
                }
            }

            foreach (var evt in type.Events)
            {
                if (HasAttribute(evt.CustomAttributes, ExcludeFromCodeCoverageFullName))
                {
                    if (evt.AddMethod is not null)
                    {
                        _ = excludedMethods.Add(evt.AddMethod);
                    }

                    if (evt.RemoveMethod is not null)
                    {
                        _ = excludedMethods.Add(evt.RemoveMethod);
                    }

                    if (evt.InvokeMethod is not null)
                    {
                        _ = excludedMethods.Add(evt.InvokeMethod);
                    }
                }
            }

            foreach (var method in type.Methods)
            {
                if (HasAttribute(method.CustomAttributes, ExcludeFromCodeCoverageFullName))
                {
                    _ = excludedMethods.Add(method);
                }

                if (excludedMethods.Contains(method))
                {
                    PropagateStateMachineExclusions(method, excludedTypes);
                }
            }
        }

        // Propagate type exclusions to any nested children discovered after state-machine marking.
        var added = true;
        while (added)
        {
            added = false;
            foreach (var type in allTypes)
            {
                if (type.DeclaringType is { } parent && excludedTypes.Contains(parent) && excludedTypes.Add(type))
                {
                    added = true;
                }
            }
        }
    }

    private static void PropagateStateMachineExclusions(MethodDefinition method, HashSet<TypeDefinition> excludedTypes)
    {
        if (!method.HasCustomAttributes)
        {
            return;
        }

        foreach (var attr in method.CustomAttributes)
        {
            if (StateMachineAttributeNames.Contains(attr.AttributeType.FullName)
                && attr.ConstructorArguments.Count == 1
                && attr.ConstructorArguments[0].Value is TypeReference stateMachineRef
                && stateMachineRef is TypeDefinition stateMachineDef)
            {
                _ = excludedTypes.Add(stateMachineDef);
            }
        }
    }

    private static bool HasAttribute(Mono.Collections.Generic.Collection<CustomAttribute> attributes, string fullName)
    {
        foreach (var attr in attributes)
        {
            if (string.Equals(attr.AttributeType.FullName, fullName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCompilerGeneratedType(TypeDefinition type) =>
        type.Name.StartsWith('<') || HasAttribute(type.CustomAttributes, CompilerGeneratedAttributeFullName);

    private static TypeDefinition GetRootType(TypeDefinition type)
    {
        var current = type;
        while (current.DeclaringType is { } parent)
        {
            current = parent;
        }

        return current;
    }

    private static string FormatRuntimeClassKey(TypeDefinition type) =>
        type.FullName.Replace('/', '+');

    private static bool TargetsNetFramework(ModuleDefinition module)
    {
        if (!module.Assembly.HasCustomAttributes)
        {
            return false;
        }

        foreach (var attr in module.Assembly.CustomAttributes)
        {
            if (string.Equals(attr.AttributeType.FullName, TargetFrameworkAttributeFullName, StringComparison.Ordinal)
                && attr.ConstructorArguments.Count >= 1
                && attr.ConstructorArguments[0].Value is string frameworkName
                && frameworkName.StartsWith(".NETFramework,", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPortablePdbFile(string pdbPath)
    {
        try
        {
            Span<byte> header = stackalloc byte[4];
            using var stream = new FileStream(pdbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return stream.Read(header) == 4
                && header[0] == (byte)'B' && header[1] == (byte)'S'
                && header[2] == (byte)'J' && header[3] == (byte)'B';
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryHydratePortableSymbols(
        string assemblyPath,
        string pdbPath,
        bool hasStandalonePdb,
        IReadOnlyList<TypeDefinition> allTypes,
        out string? unsupportedReason)
    {
        unsupportedReason = null;
        try
        {
            if (hasStandalonePdb)
            {
                var pdbBytes = File.ReadAllBytes(pdbPath);
                using var provider = System.Reflection.Metadata.MetadataReaderProvider.FromPortablePdbImage(
                    ImmutableArray.Create(pdbBytes));
                ApplyPortablePdbSequencePoints(provider.GetMetadataReader(), allTypes);
                return true;
            }

            using var peStream = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var peReader = new PEReader(peStream);
            foreach (var entry in peReader.ReadDebugDirectory())
            {
                if (entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb)
                {
                    using var provider = peReader.ReadEmbeddedPortablePdbDebugDirectoryData(entry);
                    ApplyPortablePdbSequencePoints(provider.GetMetadataReader(), allTypes);
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or IOException)
        {
            unsupportedReason = $"Cannot read Portable PDB for '{Path.GetFileName(assemblyPath)}': {ex.Message}";
            return false;
        }
    }

    private static void ApplyPortablePdbSequencePoints(
        System.Reflection.Metadata.MetadataReader pdbReader,
        IReadOnlyList<TypeDefinition> allTypes)
    {
        var methodsByRid = new Dictionary<int, MethodDefinition>();
        foreach (var type in allTypes)
        {
            foreach (var method in type.Methods)
            {
                if (method.HasBody && method.MetadataToken.RID > 0)
                {
                    methodsByRid[(int)method.MetadataToken.RID] = method;
                }
            }
        }

        var cecilDocs = new Dictionary<System.Reflection.Metadata.DocumentHandle, Document>();
        Document? hiddenFallbackDoc = null;

        Document GetCecilDocument(System.Reflection.Metadata.DocumentHandle handle)
        {
            if (handle.IsNil)
            {
                return hiddenFallbackDoc ??= new Document(string.Empty);
            }

            if (!cecilDocs.TryGetValue(handle, out var doc))
            {
                var name = pdbReader.GetString(pdbReader.GetDocument(handle).Name);
                doc = new Document(name);
                cecilDocs[handle] = doc;
            }

            return doc;
        }

        foreach (var debugHandle in pdbReader.MethodDebugInformation)
        {
            var mdi = pdbReader.GetMethodDebugInformation(debugHandle);
            if (mdi.SequencePointsBlob.IsNil)
            {
                continue;
            }

            var rid = System.Reflection.Metadata.Ecma335.MetadataTokens.GetRowNumber(debugHandle.ToDefinitionHandle());
            if (!methodsByRid.TryGetValue(rid, out var cecilMethod))
            {
                continue;
            }

            var instructionsByOffset = new Dictionary<int, Instruction>(cecilMethod.Body.Instructions.Count);
            foreach (var instr in cecilMethod.Body.Instructions)
            {
                instructionsByOffset[instr.Offset] = instr;
            }

            cecilMethod.DebugInformation.SequencePoints.Clear();
            foreach (var sp in mdi.GetSequencePoints())
            {
                if (!instructionsByOffset.TryGetValue(sp.Offset, out var targetInstr))
                {
                    continue;
                }

                var doc = GetCecilDocument(sp.Document);
                cecilMethod.DebugInformation.SequencePoints.Add(new SequencePoint(targetInstr, doc)
                {
                    StartLine = sp.StartLine,
                    StartColumn = sp.StartColumn,
                    EndLine = sp.EndLine,
                    EndColumn = sp.EndColumn,
                });
            }
        }
    }

    private static bool IsUnderDirectory(string fullPath, string directory)
    {
        var normalizedDir = Path.TrimEndingDirectorySeparator(PathNormalizer.GetFullPath(directory));
        return fullPath.StartsWith(normalizedDir + Path.DirectorySeparatorChar, PathComparison)
            || fullPath.StartsWith(normalizedDir + Path.AltDirectorySeparatorChar, PathComparison);
    }

    private static IEnumerable<TypeDefinition> EnumerateAllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var type in types)
        {
            yield return type;
            foreach (var nested in EnumerateAllTypes(type.NestedTypes))
            {
                yield return nested;
            }
        }
    }

    private sealed record ProbeReferences(
        MethodReference RegisterModule,
        MethodReference GetPoints,
        MethodReference GetBranches,
        MethodReference EnterTest,
        MethodReference EnterInstanceTest,
        MethodReference EnterClass,
        MethodReference EnterInstanceClass,
        MethodReference Restore);

    private sealed record PlannedBranch(
        Instruction Instruction,
        Instruction? SingleTarget,
        Instruction FallthroughInstruction,
        int TakenEdge,
        int FallthroughEdge,
        List<Instruction>? SwitchArms,
        int[]? SwitchEdges);

    private sealed class InMemoryAssemblyResolver : DefaultAssemblyResolver
    {
        public InMemoryAssemblyResolver(IEnumerable<string> searchDirectories)
        {
            foreach (var dir in searchDirectories.Distinct(PathComparer))
            {
                if (Directory.Exists(dir))
                {
                    AddSearchDirectory(dir);
                }
            }
        }

        public override AssemblyDefinition Resolve(AssemblyNameReference name) =>
            Resolve(name, new ReaderParameters
            {
                AssemblyResolver = this,
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });
    }
}
