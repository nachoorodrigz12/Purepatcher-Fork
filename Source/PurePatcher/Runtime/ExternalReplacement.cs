using System.Diagnostics;

namespace PurePatcher.Runtime;

// Launches the standalone PurePatcherReplacer helper, detached, so it can replace the
// installed Assembly-CSharp after this process exits (the file is locked while the game runs).
// The helper owns the relaunch: the game must only quit (see GameRestart.QuitOnly), because
// RestartManager.RequestRestart would relaunch it before the helper installs the new file.
// v4: the helper is a self-contained single-file win-x64 exe (runtime + managed dll
// embedded), so no .runtimeconfig.json and no separate PurePatcherReplacer.dll are
// required next to it, and it runs without a global .NET install or DOTNET_ROOT
// (a framework-dependent apphost dies with 0x80008083 when RimWorld is launched
// from Steam, because the game's flat Waylith runtime is not resolvable from Mods/).
internal static class ExternalReplacement {
    private const string HelperExeName = "PurePatcherReplacer.exe";

    // Returns true when the helper was launched and replacement is pending after the game quits.
    // Throws InvalidOperationException with an actionable message when the helper is not
    // deployable next to PurePatcher.dll or the anti-loop guard refuses another attempt;
    // Loader then logs the failure and the game simply continues unpatched.
    internal static bool TryLaunch(PatchState state, string fingerprint) {
        var assemblyDirectory = Path.GetDirectoryName(typeof(PurePatcherMod).Assembly.Location) ??
                                throw new InvalidOperationException(
                                    "Cannot locate the folder containing PurePatcher.dll for the external replacer.");
        var helperExe = Path.Combine(assemblyDirectory, HelperExeName);

        // v4 single-file: only the exe is required. The managed dll and the .NET
        // runtime are embedded in it; PurePatcherReplacer.dll / .runtimeconfig.json
        // from a framework-dependent publish are obsolete and, if present, ignored.
        if (!File.Exists(helperExe)) {
            throw new InvalidOperationException(
                $"PurePatcherReplacer is missing next to PurePatcher.dll (searched '{assemblyDirectory}'; " +
                $"missing: {HelperExeName}). Copy the self-contained single-file {HelperExeName} next to " +
                "PurePatcher.dll to enable external replacement (no .NET install or DOTNET_ROOT needed).");
        }

        if (!state.TryRegisterExternalReplacement(fingerprint)) {
            throw new InvalidOperationException(
                $"PurePatcher gave up external replacement for {fingerprint} after repeated attempts. " +
                "Verify the game files in Steam to retry; details are in '%TEMP%\\purepatcher-replacer.log'.");
        }

        var target = state.InstalledAssemblyPath;
        var source = state.PatchedAssemblyPath(fingerprint);
        if (!File.Exists(source)) {
            throw new InvalidOperationException($"Patched assembly was not written to '{source}'.");
        }

        // The vanilla baseline doubles as the helper's backup: it already holds the pristine
        // installed file, and the helper never overwrites an existing backup.
        var backup = state.VanillaAssemblyPath;
        var gameExe = ResolveGameExecutable();

        var startInfo = new ProcessStartInfo(helperExe) {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--target");
        startInfo.ArgumentList.Add(target);
        startInfo.ArgumentList.Add("--source");
        startInfo.ArgumentList.Add(source);
        startInfo.ArgumentList.Add("--backup");
        startInfo.ArgumentList.Add(backup);
        startInfo.ArgumentList.Add("--exe");
        startInfo.ArgumentList.Add(gameExe);
        startInfo.ArgumentList.Add("--pid");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
        startInfo.ArgumentList.Add("--");
        foreach (var arg in Environment.GetCommandLineArgs().Skip(1)) startInfo.ArgumentList.Add(arg);

        // Fully qualified: PurePatcher.Process (a namespace in this assembly) shadows System.Diagnostics.Process.
        System.Diagnostics.Process? process;
        try {
            process = System.Diagnostics.Process.Start(startInfo);
        } catch (Exception ex) {
            throw new InvalidOperationException($"Failed to launch the external replacer '{helperExe}': {ex.Message}", ex);
        }

        if (process == null) {
            throw new InvalidOperationException($"Launching the external replacer '{helperExe}' returned no process.");
        }

        using (process) {
            Logger.Info($"External replacer started (PID {process.Id}); it will install the patched assembly " +
                        $"after the game exits and relaunch '{gameExe}'.");
            Logger.Verbose($"External replacer: target='{target}' source='{source}' backup='{backup}' gamePid={Environment.ProcessId}");
        }

        return true;
    }

    // Prefer the real executable the user/Steam launched. On an apphost,
    // MainModule is the .exe while GetCommandLineArgs()[0] may name the managed .dll.
    private static string ResolveGameExecutable() {
        string? mainModule = null;
        try {
            mainModule = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
        } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) {
            // Fall through to the command-line fallback below.
        }

        if (!string.IsNullOrWhiteSpace(mainModule)) {
            if (mainModule.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) {
                var exeCandidate = Path.ChangeExtension(mainModule, ".exe");
                if (File.Exists(exeCandidate)) return exeCandidate;
            } else {
                return mainModule;
            }
        }

        var firstArg = Environment.GetCommandLineArgs().FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(firstArg)) {
            if (firstArg.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) {
                var exeCandidate = Path.ChangeExtension(firstArg, ".exe");
                if (File.Exists(exeCandidate)) return exeCandidate;
            }

            return firstArg;
        }

        return "RimWorld.exe";
    }
}
