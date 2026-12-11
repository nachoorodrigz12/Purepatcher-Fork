using JetBrains.Annotations;
using Verse;

namespace PurePatcher;

[UsedImplicitly]
internal class PurePatcherMod : Mod {
    private const string CmdArgVerbose = "verbose";

    public PurePatcherMod(ModContentPack content) : base(content) {
        InitLogger();
        Loader.Reload(content.PackageId);
    }

    private static void InitLogger() {
        Logger.InfoFunc = msg => Log.Message("[PurePatcher]: " + msg);
        Logger.ErrorFunc = msg => Log.Error($"[PurePatcher]: " + msg);
        Logger.WarningFunc = msg => Log.Warning("[PurePatcher]: " + msg);

        // Opt-in verbose: the existing "verbose" command-line argument, or the
        // PUREPATCHER_VERBOSE=1 environment variable (same convention, no new arg).
        if (GenCommandLine.CommandLineArgPassed(CmdArgVerbose) ||
            Environment.GetEnvironmentVariable("PUREPATCHER_VERBOSE") == "1") {
            Logger.VerboseFunc = msg => Log.Message($"PurePatcher Verbose: {msg}");
        }
    }
}