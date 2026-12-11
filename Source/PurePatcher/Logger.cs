namespace PurePatcher;

internal static class Logger {
    internal static Action<string>? InfoFunc;
    internal static Action<string>? ErrorFunc;
    internal static Action<string>? VerboseFunc;
    internal static Action<string>? WarningFunc;

    internal static void Info(string msg) => InfoFunc?.Invoke(msg);

    internal static void Error(string msg) => ErrorFunc?.Invoke(msg);

    internal static void Verbose(string msg) => VerboseFunc?.Invoke(msg);

    // Always visible (unlike Verbose): falls back to Info when no warning sink is wired.
    internal static void Warning(string msg) => (WarningFunc ?? InfoFunc)?.Invoke(msg);
}