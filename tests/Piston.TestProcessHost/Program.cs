// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Piston.TestProcessHost;

public static class Program
{
    private static SafeFileHandle? _job;

    public static async Task<int> Main(string[] args)
    {
        if (args[0] == "--spawn-tree")
        {
            File.WriteAllText(Path.Combine(args[1], "target.pid"), Environment.ProcessId.ToString());
            using var branch = Process.Start(TreeStart("--spawn-branch", args[1]))
                ?? throw new InvalidOperationException("Could not start the tree branch.");
            await branch.WaitForExitAsync();
            File.WriteAllText(Path.Combine(args[1], "ready"), "");
            if (!bool.Parse(args[2]))
            {
                await Task.Delay(TimeSpan.FromMinutes(1));
            }
            return 0;
        }

        if (args[0] == "--spawn-branch")
        {
            using var leaf = Process.Start(TreeStart("--hold-tree", args[1]))
                ?? throw new InvalidOperationException("Could not start the tree leaf.");
            return 0;
        }

        if (args[0] == "--hold-tree")
        {
            File.WriteAllText(Path.Combine(args[1], "descendant.pid"), Environment.ProcessId.ToString());
            await Task.Delay(TimeSpan.FromMinutes(1));
            return 0;
        }

        if (args[0] == "--hold-output")
        {
            if (args.Length > 1)
            {
                File.WriteAllText(Path.Combine(args[1], $"output-holder-{Environment.ProcessId}"), "");
            }
            await Task.Delay(TimeSpan.FromMinutes(1));
            return 0;
        }

        if (args[0] == "--hang")
        {
            HangingFixture.Hang(args[1]);
            return 0;
        }

        if (args[0] == "--spawn-output-holder")
        {
            var holderStart = new ProcessStartInfo("dotnet") { UseShellExecute = false };
            holderStart.ArgumentList.Add(typeof(Program).Assembly.Location);
            holderStart.ArgumentList.Add("--hold-output");
            if (args.Length > 1)
            {
                holderStart.ArgumentList.Add(args[1]);
            }
            using var holder = Process.Start(holderStart)
                ?? throw new InvalidOperationException("Could not start the output holder.");
            Console.WriteLine(holder.Id);
            return 0;
        }

        if (args[0] == "--write-output")
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            Console.WriteLine("stdout");
            Console.Error.WriteLine("stderr");
            return 7;
        }

        if (args[0] == "--echo-arguments")
        {
            if (OperatingSystem.IsWindows() && GetConsoleWindow() != IntPtr.Zero)
            {
                throw new InvalidOperationException("Test command unexpectedly has a console window.");
            }

            Console.WriteLine(JsonSerializer.Serialize(args[1..]));
            Console.Error.WriteLine("stderr");
            return 7;
        }

        if (args[0] == "--server")
        {
            if (Environment.GetEnvironmentVariable("PISTON_WARM_HOST") == "1")
            {
                return await FakeMtpServer.RunAsync(int.Parse(args[^1], System.Globalization.CultureInfo.InvariantCulture));
            }

            Console.Error.WriteLine("Test host failed before connecting.");
            return 1;
        }

        // Keep the handle rooted until OS process exit: explicitly closing a job
        // containing this host would kill the host before it returns its exit code.
        _job = OperatingSystem.IsWindows() ? CreateJob() : null;
        if (_job is null && setsid() == -1)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var start = new ProcessStartInfo(args[0])
        {
            UseShellExecute = false,
        };
        if (args[1].Length > 0)
        {
            start.Arguments = args[1];
        }
        else
        {
            foreach (var argument in args.Skip(2))
            {
                start.ArgumentList.Add(argument);
            }
        }

        using var child = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start test child process.");
        await child.WaitForExitAsync();
        return child.ExitCode;
    }

    private static ProcessStartInfo TreeStart(string mode, string root)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(root);
        return start;
    }

    private static SafeFileHandle CreateJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            var limits = new JobLimits { Basic = new BasicLimits { Flags = 0x2000 } };
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>())
                || !AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int setsid();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle job, int informationClass, ref JobLimits information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}
