using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GameVM.Compiler.Specs.Support;

public static class MameRunner
{
    /// <summary>
    /// True when a usable MAME executable was located (local .tools install,
    /// PATH, or Flatpak). Dev environments without MAME installed must skip
    /// MAME scenarios rather than fail them.
    /// </summary>
    public static bool IsAvailable => GetMameExecutable() != null;

    /// <summary>
    /// Opt-out escape hatch: set GAMEVM_SKIP_MAME=1 to skip MAME scenarios even
    /// when MAME is installed (e.g. a headless host with no display available).
    /// </summary>
    public static bool SkipRequested =>
        string.Equals(Environment.GetEnvironmentVariable("GAMEVM_SKIP_MAME"), "1",
            StringComparison.Ordinal);

    /// <summary>
    /// A fresh ROM path for each run. The suite runs scenarios in parallel,
    /// so a fixed path would let one run overwrite (or lock) another run's
    /// ROM — a long MAME run holds its ROM open and every scenario starting
    /// in that window fails with a sharing violation.
    /// </summary>
    internal static string UniqueRomPath(string testOutputDir) =>
        Path.Combine(testOutputDir, $"gamevm_test_{Guid.NewGuid():N}.bin");

    public static async Task<string> Run(byte[] rom, string monitorScriptPath)
    {
        var root = FindProjectRoot(AppContext.BaseDirectory);
        var testOutputDir = Path.Combine(root, "TestResults", "MameExecution");
        if (!Directory.Exists(testOutputDir))
        {
            Directory.CreateDirectory(testOutputDir);
        }
        var tempRomPath = UniqueRomPath(testOutputDir);
        await File.WriteAllBytesAsync(tempRomPath, rom);

        try
        {
            var mameExe = GetMameExecutable();
            if (string.IsNullOrEmpty(mameExe))
            {
                throw new Exception("MAME is not installed. Please run 'dotnet run --project src/GameVM.DevTools -- mame install' first, or set GAMEVM_SKIP_MAME=1 to skip MAME scenarios.");
            }

            // Run unthrottled with no video: the Lua monitor exits MAME as soon as
            // it sees the program's halt loop (JMP *). The process timeout below
            // is the backstop for a program that never halts (hung test = failure).
            string args;
            if (mameExe == "flatpak")
            {
                args = $"run org.mamedev.MAME -nothrottle -video none -sound none a2600 -cart \"{tempRomPath}\" -autoboot_script \"{monitorScriptPath}\"";
            }
            else
            {
                args = $"-nothrottle -video none -sound none a2600 -cart \"{tempRomPath}\" -autoboot_script \"{monitorScriptPath}\"";
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = mameExe,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = (mameExe == "flatpak") ? AppContext.BaseDirectory : Path.GetDirectoryName(mameExe)
            };

            using var process = Process.Start(startInfo);
            if (process == null)
            {
                throw new Exception("Failed to start MAME.");
            }

            // Read output with timeout to prevent hanging
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            // Wait for process to complete with timeout.
            // The Lua monitor exits MAME on halt; this timeout catches hung programs.
            bool exited = process.WaitForExit(60000); // 60 second timeout

            if (!exited)
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(5000); // Give it 5 seconds to terminate
                }
                catch
                {
                    // Ignore cleanup errors
                }
                throw new Exception("MAME process timed out after 60 seconds (program never reached halt loop).");
            }

            // Get the output
            string output = await outputTask;
            string error = await errorTask;

            return output + "\n" + error;
        }
        finally
        {
            try
            {
                File.Delete(tempRomPath);
            }
            catch
            {
                // Scratch file; a lingering MAME process may still hold it.
            }
        }
    }

    private static string? GetMameExecutable()
    {
        var root = FindProjectRoot(AppContext.BaseDirectory);
        var toolsDir = Path.Combine(root, ".tools", "mame");
        string binaryName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "mame.exe" : "mame";

        if (Directory.Exists(toolsDir))
        {
            var files = Directory.GetFiles(toolsDir, binaryName, SearchOption.AllDirectories);
            if (files.Length > 0) return files[0];
        }

        if (IsCommandInPath(binaryName)) return binaryName;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && IsFlatpakInstalled()) return "flatpak";

        return null;
    }

    private static string FindProjectRoot(string currentDir)
    {
        var dir = new DirectoryInfo(currentDir);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GameVM.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }

    private static bool IsCommandInPath(string command)
    {
        try
        {
            string whichCmd = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "where" : "which";
            var startInfo = new ProcessStartInfo
            {
                FileName = whichCmd,
                Arguments = command,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(startInfo);
            if (process != null)
            {
                bool exited = process.WaitForExit(5000); // 5 second timeout
                if (!exited)
                {
                    try
                    {
                        process.Kill();
                        process.WaitForExit(1000);
                    }
                    catch
                    {
                        // Ignore cleanup errors
                    }
                }
                return process.ExitCode == 0;
            }
            return false;
        }
        catch { return false; }
    }

    private static bool IsFlatpakInstalled()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "flatpak",
                Arguments = "info org.mamedev.MAME",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(startInfo);
            if (process != null)
            {
                bool exited = process.WaitForExit(5000); // 5 second timeout
                if (!exited)
                {
                    try
                    {
                        process.Kill();
                        process.WaitForExit(1000);
                    }
                    catch
                    {
                        // Ignore cleanup errors
                    }
                }
                return process.ExitCode == 0;
            }
            return false;
        }
        catch { return false; }
    }
}
