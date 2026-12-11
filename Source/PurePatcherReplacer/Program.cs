using System.Diagnostics;
using System.Security.Cryptography;

namespace PurePatcherReplacer;

// Exit codes:
//   0 success (replaced and relaunched, or relaunch skipped because --exe is empty;
//              in --restore mode: backup restored and verified over the target)
//   1 unexpected failure (in --restore mode: the restore copy failed, target untouched)
//   2 usage/validation failure (nothing touched, nothing relaunched)
//   3 game PID did not exit within the timeout (nothing touched, nothing relaunched)
//   4 backup step failed (target untouched; relaunched only if verified intact)
//   5 replacement failed (relaunched only if the original was restored and verified)
//   6 replacement/restore finished but relaunch failed (target is in a verified state)
internal static class Program {
    private const int ExitOk = 0;
    private const int ExitUnexpected = 1;
    private const int ExitUsage = 2;
    private const int ExitPidTimeout = 3;
    private const int ExitBackupFailed = 4;
    private const int ExitReplaceFailed = 5;
    private const int ExitRelaunchFailed = 6;

    private const int DefaultWaitTimeoutMs = 180_000;
    private const int PollIntervalMs = 250;

    private static readonly object LogLock = new();
    private static string _logPath = Path.Combine(Path.GetTempPath(), "purepatcher-replacer.log");

    private static int Main(string[] args) {
        try {
            return Run(args);
        } catch (Exception ex) {
            Log($"FATAL unexpected failure: {ex}");
            return ExitUnexpected;
        }
    }

    private static int Run(string[] args) {
        // Restore mode: PurePatcherReplacer --restore <backup> <target>
        // Copies the backup over the target (SHA-256 verified, atomic via temp file),
        // relaunches nothing. Exit codes: 0 restored+verified, 2 validation, 1 copy failure.
        if (args.Length > 0 &&
            (args[0] == "--restore" || args[0].StartsWith("--restore=", StringComparison.Ordinal))) {
            return RunRestore(args);
        }

        string? target = null;
        string? source = null;
        string? backup = null;
        var exe = "";
        var pid = 0;
        var waitTimeoutMs = DefaultWaitTimeoutMs;
        var gameArgs = new List<string>();

        for (var i = 0; i < args.Length; i++) {
            var token = args[i];
            if (token == "--") {
                for (var j = i + 1; j < args.Length; j++) gameArgs.Add(args[j]);
                break;
            }

            string? inlineValue = null;
            var name = token;
            var equals = token.IndexOf('=');
            if (token.StartsWith("--", StringComparison.Ordinal) && equals > 2) {
                name = token[..equals];
                inlineValue = token[(equals + 1)..];
            }

            string RequireValue() {
                if (inlineValue != null) return inlineValue;
                if (i + 1 >= args.Length) throw new UsageException($"Option '{name}' requires a value.");
                return args[++i];
            }

            switch (name) {
                case "--target":
                    target = RequireValue();
                    break;
                case "--source":
                    source = RequireValue();
                    break;
                case "--backup":
                    backup = RequireValue();
                    break;
                case "--exe":
                    exe = RequireValue();
                    break;
                case "--pid":
                    var pidText = RequireValue();
                    if (!int.TryParse(pidText, out pid)) throw new UsageException($"Invalid --pid value '{pidText}'.");
                    break;
                case "--wait-timeout-ms":
                    var timeoutText = RequireValue();
                    if (!int.TryParse(timeoutText, out waitTimeoutMs) || waitTimeoutMs < 0) {
                        throw new UsageException($"Invalid --wait-timeout-ms value '{timeoutText}'.");
                    }
                    break;
                case "--log":
                    _logPath = RequireValue();
                    break;
                default:
                    throw new UsageException($"Unknown option '{token}'.");
            }
        }

        try {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_logPath))!);
        } catch {
            // Logging must never abort the replacement; the exit code still reports the outcome.
        }

        Log($"start helperPid={Environment.ProcessId} waitPid={pid} waitTimeoutMs={waitTimeoutMs} " +
            $"target='{target}' source='{source}' backup='{backup}' exe='{exe}' gameArgs=[{string.Join(" ", gameArgs)}]");

        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(backup)) {
            Log("ERROR --target, --source and --backup are required. " +
                "Usage: PurePatcherReplacer --target <dll> --source <patched> --backup <backup> --exe <exe> --pid <pid> -- <game args...>");
            return ExitUsage;
        }

        if (pid == Environment.ProcessId) {
            Log("ERROR --pid is this helper's own PID; refusing to wait for itself.");
            return ExitUsage;
        }

        target = Path.GetFullPath(target);
        source = Path.GetFullPath(source);
        backup = Path.GetFullPath(backup);

        if (!File.Exists(source)) {
            Log($"ERROR source does not exist: '{source}'. Nothing was touched.");
            return ExitUsage;
        }

        if (new FileInfo(source).Length == 0) {
            Log($"ERROR source is empty: '{source}'. Nothing was touched.");
            return ExitUsage;
        }

        if (!File.Exists(target)) {
            Log($"ERROR target does not exist: '{target}'. Nothing was touched.");
            return ExitUsage;
        }

        string sourceHash;
        string targetHashBefore;
        try {
            sourceHash = HashFile(source);
            targetHashBefore = HashFile(target);
        } catch (Exception ex) {
            Log($"ERROR could not hash source/target before waiting: {ex.Message}. Nothing was touched.");
            return ExitUsage;
        }

        Log($"validated source={new FileInfo(source).Length}B sha256={Short(sourceHash)} " +
            $"target={new FileInfo(target).Length}B sha256={Short(targetHashBefore)}");
        if (sourceHash == targetHashBefore) {
            Log("INFO source is already byte-identical to target; the copy below is a no-op replacement.");
        }

        if (!WaitForPid(pid, waitTimeoutMs)) {
            Log($"ERROR game PID {pid} did not exit within {waitTimeoutMs} ms. Target untouched, game NOT relaunched by the helper.");
            return ExitPidTimeout;
        }

        // Backup phase: an existing backup is never overwritten.
        string backupHash;
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            if (File.Exists(backup)) {
                if (new FileInfo(backup).Length == 0) {
                    throw new IOException($"Existing backup is empty: '{backup}'.");
                }

                backupHash = HashFile(backup);
                Log($"backup already exists, keeping it: '{backup}' {new FileInfo(backup).Length}B sha256={Short(backupHash)}");
            } else {
                // Re-hash here: from now on only this helper touches the target.
                targetHashBefore = HashFile(target);
                AtomicCopy(target, backup, overwrite: false, targetHashBefore);
                backupHash = HashFile(backup);
                if (backupHash != targetHashBefore) {
                    throw new IOException("Backup verification failed (hash mismatch after copy).");
                }

                Log($"backup created: '{backup}' {new FileInfo(backup).Length}B sha256={Short(backupHash)}");
            }
        } catch (Exception ex) {
            Log($"ERROR backup step failed: {ex.Message}");
            var intact = false;
            try {
                intact = HashFile(target) == targetHashBefore;
            } catch (Exception verifyEx) {
                Log($"ERROR could not verify target after backup failure: {verifyEx.Message}");
            }

            if (intact) {
                Log("INFO target was not touched and is verified intact; relaunching it as-is.");
                if (!Relaunch(exe, gameArgs)) Log("ERROR relaunch after backup failure also failed; launch the game manually.");
            } else {
                Log("ERROR target could not be verified intact; NOT relaunching.");
            }

            return ExitBackupFailed;
        }

        // Replacement phase: temp file in the same directory + atomic move over the target.
        try {
            AtomicCopy(source, target, overwrite: true, sourceHash);
            var installedHash = HashFile(target);
            if (installedHash != sourceHash) {
                throw new IOException($"Post-install verification failed (expected sha256={Short(sourceHash)}, got {Short(installedHash)}).");
            }

            Log($"installed patched assembly: '{target}' sha256={Short(installedHash)}");
        } catch (Exception ex) {
            Log($"ERROR replacement failed: {ex.Message}. Attempting to restore the backup over the target.");
            var restored = false;
            try {
                AtomicCopy(backup, target, overwrite: true, backupHash);
                restored = HashFile(target) == backupHash;
                Log(restored
                    ? $"restored original from backup: '{target}' sha256={Short(backupHash)}"
                    : "ERROR restore verification failed (hash mismatch after restore copy).");
            } catch (Exception restoreEx) {
                Log($"ERROR restore failed: {restoreEx.Message}. Target may be corrupt; NOT relaunching.");
            }

            if (restored) {
                Log("INFO original restored and verified; relaunching the game with the original assembly.");
                if (!Relaunch(exe, gameArgs)) Log("ERROR relaunch after restore failed; launch the game manually.");
            }

            return ExitReplaceFailed;
        }

        if (!Relaunch(exe, gameArgs)) {
            Log("ERROR replacement is installed and verified, but relaunch failed. Launch the game manually.");
            return ExitRelaunchFailed;
        }

        Log("done: replacement installed and game relaunched (or relaunch skipped).");
        return ExitOk;
    }

    private static int RunRestore(string[] args) {
        string? backup = null;
        string? target = null;
        var positionals = new List<string>();

        for (var i = 0; i < args.Length; i++) {
            var token = args[i];
            if (i == 0) {
                if (token.StartsWith("--restore=", StringComparison.Ordinal)) {
                    backup = token["--restore=".Length..];
                }

                continue;
            }

            if (token == "--log" || token.StartsWith("--log=", StringComparison.Ordinal)) {
                string value;
                if (token.StartsWith("--log=", StringComparison.Ordinal)) {
                    value = token["--log=".Length..];
                } else {
                    if (i + 1 >= args.Length) {
                        Log("ERROR Option '--log' requires a value. Usage: PurePatcherReplacer --restore <backup> <target>");
                        return ExitUsage;
                    }

                    value = args[++i];
                }

                _logPath = value;
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal)) {
                Log($"ERROR Unknown option '{token}' in restore mode. Usage: PurePatcherReplacer --restore <backup> <target>");
                return ExitUsage;
            }

            positionals.Add(token);
        }

        if (backup == null && positionals.Count > 0) {
            backup = positionals[0];
            positionals.RemoveAt(0);
        }

        if (positionals.Count == 1 && target == null) {
            target = positionals[0];
            positionals.RemoveAt(0);
        }

        try {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_logPath))!);
        } catch {
            // Logging must never abort the restore; the exit code still reports the outcome.
        }

        Log($"start restore mode helperPid={Environment.ProcessId} backup='{backup}' target='{target}'");

        if (string.IsNullOrWhiteSpace(backup) || string.IsNullOrWhiteSpace(target) || positionals.Count > 0) {
            Log("ERROR --restore requires exactly <backup> <target>. " +
                "Usage: PurePatcherReplacer --restore <backup> <target>");
            return ExitUsage;
        }

        backup = Path.GetFullPath(backup);
        target = Path.GetFullPath(target);

        if (string.Equals(backup, target, StringComparison.OrdinalIgnoreCase)) {
            Log($"ERROR backup and target are the same file: '{target}'. Nothing was touched.");
            return ExitUsage;
        }

        if (!File.Exists(backup)) {
            Log($"ERROR backup does not exist: '{backup}'. Nothing was touched.");
            return ExitUsage;
        }

        if (new FileInfo(backup).Length == 0) {
            Log($"ERROR backup is empty: '{backup}'. Nothing was touched.");
            return ExitUsage;
        }

        if (!File.Exists(target)) {
            Log($"ERROR target does not exist: '{target}'. Nothing was touched.");
            return ExitUsage;
        }

        string backupHash;
        try {
            backupHash = HashFile(backup);
        } catch (Exception ex) {
            Log($"ERROR could not hash backup before restoring: {ex.Message}. Nothing was touched.");
            return ExitUsage;
        }

        Log($"restore validated backup={new FileInfo(backup).Length}B sha256={Short(backupHash)}");

        try {
            AtomicCopy(backup, target, overwrite: true, backupHash);
            var restoredHash = HashFile(target);
            if (restoredHash != backupHash) {
                Log($"ERROR restore verification failed (expected sha256={Short(backupHash)}, got {Short(restoredHash)}).");
                return ExitUnexpected;
            }

            Log($"restored backup over target: '{target}' sha256={Short(restoredHash)}");
            Log("done: restore finished and verified (no relaunch in restore mode).");
            return ExitOk;
        } catch (Exception ex) {
            // AtomicCopy only replaces the target with a complete, verified temp file;
            // a failure (e.g. target locked) leaves the target untouched.
            Log($"ERROR restore failed: {ex.Message}. Target was not replaced (atomic copy) and nothing was relaunched.");
            return ExitUnexpected;
        }
    }

    private static bool WaitForPid(int pid, int timeoutMs) {
        if (pid <= 0) {
            Log("INFO no game PID given (--pid <= 0); skipping the wait.");
            return true;
        }

        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true) {
            try {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) {
                    Log($"INFO game PID {pid} has exited.");
                    return true;
                }
            } catch (ArgumentException) {
                Log($"INFO game PID {pid} not found (already exited).");
                return true;
            } catch (InvalidOperationException) {
                Log($"INFO game PID {pid} is no longer valid (already exited).");
                return true;
            } catch (Exception ex) {
                Log($"WARN checking game PID {pid} failed transiently: {ex.Message}; retrying.");
            }

            if (DateTime.UtcNow >= deadline) return false;
            Thread.Sleep(PollIntervalMs);
        }
    }

    private static bool Relaunch(string exe, List<string> gameArgs) {
        if (string.IsNullOrWhiteSpace(exe)) {
            Log("INFO relaunch skipped (--exe is empty).");
            return true;
        }

        var hasDirectory = exe.Contains(Path.DirectorySeparatorChar) || exe.Contains(Path.AltDirectorySeparatorChar);
        if (hasDirectory && !File.Exists(exe)) {
            Log($"ERROR cannot relaunch, executable not found: '{exe}'.");
            return false;
        }

        var startInfo = new ProcessStartInfo(exe) {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = hasDirectory ? Path.GetDirectoryName(Path.GetFullPath(exe))! : Environment.CurrentDirectory
        };
        foreach (var arg in gameArgs) startInfo.ArgumentList.Add(arg);

        try {
            using var process = Process.Start(startInfo);
            if (process == null) {
                Log($"ERROR relaunch of '{exe}' returned no process.");
                return false;
            }

            Log($"relaunched '{exe}' with args [{string.Join(" ", gameArgs)}] as PID {process.Id}.");
            return true;
        } catch (Exception ex) {
            Log($"ERROR relaunch of '{exe}' failed: {ex.Message}");
            return false;
        }
    }

    // Copies to a fresh temp file in the destination directory, verifies its hash, then moves it over.
    // The destination is only ever replaced by a complete, verified file (or not at all on failure).
    private static void AtomicCopy(string sourcePath, string destPath, bool overwrite, string? expectedHash) {
        var directory = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".purepatcher-replacer.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try {
            File.Copy(sourcePath, temp, false);
            if (expectedHash != null) {
                var copyHash = HashFile(temp);
                if (copyHash != expectedHash) {
                    throw new IOException($"Copy verification failed for '{destPath}' (expected sha256={Short(expectedHash)}, got {Short(copyHash)}).");
                }
            }

            File.Move(temp, destPath, overwrite);
        } finally {
            try {
                if (File.Exists(temp)) File.Delete(temp);
            } catch {
                // Best effort: a leftover temp file is reported by the caller through the failure path.
            }
        }
    }

    private static string HashFile(string path) {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private static string Short(string hash) => hash[..Math.Min(16, hash.Length)];

    private static void Log(string message) {
        var line = $"{DateTimeOffset.Now:O} [PurePatcherReplacer] {message}";
        lock (LogLock) {
            try {
                File.AppendAllText(_logPath, line + Environment.NewLine);
            } catch {
                // The log file must never break the replacement itself.
            }
        }

        try {
            Console.WriteLine(line);
        } catch {
            // No console is attached when launched detached by the game.
        }
    }

    private sealed class UsageException(string message) : Exception(message);
}
