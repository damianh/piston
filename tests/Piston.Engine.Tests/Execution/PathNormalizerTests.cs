// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Execution;
using Xunit;

namespace Piston.Engine.Tests.Execution;

public sealed class PathNormalizerTests
{
    [Theory]
    [InlineData(@"\\?\D:\Repo\src\..\..\App.slnx", @"D:\App.slnx")]
    [InlineData(@"\\?\UNC\server\share\Repo\src\..\App.slnx", @"\\server\share\Repo\App.slnx")]
    [InlineData(@"\\?\unc\server\share\Repo\.\App.slnx", @"\\server\share\Repo\App.slnx")]
    [InlineData(@"\\?\UNC\aux\share\Repo\App.slnx", @"\\aux\share\Repo\App.slnx")]
    [InlineData(@"\\?\UNC\server\CON\Repo\App.slnx", @"\\server\CON\Repo\App.slnx")]
    public void ExtendedPaths_ResolveDotSegmentsAndPreserveCase(string input, string expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        (PathNormalizer.GetFullPath(input)).ShouldBe(expected);
        (PathNormalizer.GetFullPath(expected)).ShouldBe(expected);
    }

    [Theory]
    [InlineData(@"\\?\D:\literal.\App.slnx")]
    [InlineData(@"\\?\D:\literal \App.slnx")]
    [InlineData(@"\\?\UNC\server\share\literal.\App.slnx")]
    [InlineData(@"\\?\UNC\server.\share\App.slnx")]
    [InlineData(@"\\?\UNC\server\share \App.slnx")]
    [InlineData(@"\\?\UNC\server\share\CON\App.slnx")]
    [InlineData(@"\\?\D:\Repo\NUL.txt")]
    [InlineData(@"\\?\D:\Repo\COM1\App.slnx")]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\App.slnx")]
    public void NamespaceDependentPaths_AreNotChanged(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        (PathNormalizer.GetFullPath(path)).ShouldBe(path);
    }

    [Fact]
    public void RelativePaths_UseTheNormalizedBaseDirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        (PathNormalizer.GetFullPath(@"..\..\App.slnx", @"\\?\D:\Repo\src\nested")).ShouldBe(@"D:\Repo\App.slnx");
    }

    [Fact]
    public void LongSdkWorkingDirectory_PreservesSdkSelectionOrReportsTheLimit()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var temporary = Directory.CreateTempSubdirectory("piston-sdk-path-").FullName;
        try
        {
            var path = temporary;
            File.WriteAllText(Path.Combine(temporary, "global.json"), """{"sdk":{"version":"11.0.100"}}""");
            while (path.Length < 280)
            {
                path = Path.Combine(path, "nested-directory");
            }
            _ = Directory.CreateDirectory(path);
            var cwd = PathNormalizer.GetSdkWorkingDirectory(@"\\?\" + path);
            (cwd.Length < 260).ShouldBeTrue();
            (path).StartsWith(cwd + "\\", StringComparison.Ordinal).ShouldBeTrue();
            (PathNormalizer.GetSdkWorkingDirectory(path)).ShouldBe(cwd);

            File.WriteAllText(Path.Combine(path, "global.json"), """{"sdk":{"version":"11.0.100"}}""");
            var error = (() => PathNormalizer.GetSdkWorkingDirectory(path)).ShouldThrowExactly<PathTooLongException>();
            (error.Message).ShouldContain("SDK selection");
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    [Fact]
    public void NonWindowsPaths_KeepNativeSemantics()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const string path = @"\\?\D:\Repo\App.slnx";
        (PathNormalizer.GetFullPath(path)).ShouldBe(Path.GetFullPath(path));
    }

    [Fact]
    public void SdkWorkingDirectory_HandlesWindowsProcessBoundaryAndRenormalizesParent()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var temporary = Directory.CreateTempSubdirectory("piston-sdk-boundary-").FullName;
        try
        {
            var parent = temporary;
            while (parent.Length + 18 < 255)
            {
                parent = Path.Combine(parent, "nested-directory");
            }
            parent = Path.Combine(parent, new string('a', 255 - parent.Length - 1));
            _ = Directory.CreateDirectory(parent);
            File.WriteAllText(Path.Combine(parent, "global.json"), """{"sdk":{"version":"11.0.100"}}""");
            var literal = @"\\?\" + Path.Combine(parent, "literal.");
            _ = Directory.CreateDirectory(literal);

            (PathNormalizer.GetSdkWorkingDirectory(literal)).ShouldBe(parent);

            var atLimit = Path.Combine(parent, "abc");
            var belowLimit = Path.Combine(parent, "ab");
            _ = Directory.CreateDirectory(atLimit);
            _ = Directory.CreateDirectory(belowLimit);
            (atLimit.Length).ShouldBe(259);
            (belowLimit.Length).ShouldBe(258);
            (PathNormalizer.GetSdkWorkingDirectory(atLimit)).ShouldBe(parent);
            (PathNormalizer.GetSdkWorkingDirectory(belowLimit)).ShouldBe(belowLimit);
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }
}
