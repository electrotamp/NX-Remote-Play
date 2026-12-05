using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace NxRemotePlay.Client.Core
{
    // Crash dumps for crashes no exception handler can catch (the runtime ending the process after native code damaged
    // memory). .NET writes one only if DOTNET_DbgEnableMiniDump is set before the runtime starts, so on Windows
    // the app starts itself once more with it set and the first process exits. createdump.exe ships beside the exe.
    // Dumps stay on this PC; the support report lists them and the user decides whether to send one.
    internal static class CrashDumps
    {
        const string Marker = "NXRP_CRASH_DUMPS";
        const int Keep = 2;

        public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NX-Remote-Play", "Diagnostics", "CrashDumps");

        // The runtime looks for createdump.exe beside a self-contained exe, or in the shared runtime folder.
        static bool CreateDumpAvailable(string exe) =>
            File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "createdump.exe")) ||
            File.Exists(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "createdump.exe"));

        public static bool Enabled => Environment.GetEnvironmentVariable("DOTNET_DbgEnableMiniDump") == "1";

        // Returns true when a copy with dumps on was started, so this process should exit.
        public static bool Relaunch(IEnumerable<string> args)
        {
            using var started = Start(args);
            return started is not null;
        }

        internal static Process? Start(IEnumerable<string> args, string? directory = null)
        {
            if (!OperatingSystem.IsWindows() || Enabled || Environment.GetEnvironmentVariable(Marker) == "1")
                return null;
            var exe = Environment.ProcessPath;
            if (exe is null || !CreateDumpAvailable(exe))
                return null;
            try
            {
                directory ??= DefaultDirectory;
                Directory.CreateDirectory(directory);
                var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                start.Environment[Marker] = "1";
                start.Environment["DOTNET_DbgEnableMiniDump"] = "1";
                // 2 = heap: enough memory to see what overwrote what. Large, so only the newest two are kept.
                start.Environment["DOTNET_DbgMiniDumpType"] = "2";
                start.Environment["DOTNET_DbgMiniDumpName"] = Path.Combine(directory, "NX-Remote-Play-%t-%p.dmp");
                return Process.Start(start);
            }
            catch (Exception ex)
            {
                Program.LogError("crash dumps", ex);
                return null;
            }
        }

        public static FileInfo[] List(string? directory = null)
        {
            try { return new DirectoryInfo(directory ?? DefaultDirectory).GetFiles("*.dmp").OrderByDescending(f => f.LastWriteTimeUtc).ToArray(); }
            catch (IOException) { return Array.Empty<FileInfo>(); }
            catch (UnauthorizedAccessException) { return Array.Empty<FileInfo>(); }
        }

        public static void Prune(string? directory = null)
        {
            foreach (var old in List(directory).Skip(Keep))
            {
                try { old.Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
