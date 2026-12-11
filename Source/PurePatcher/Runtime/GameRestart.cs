using UnityEngine;
using Waylith;

namespace PurePatcher.Runtime;

internal static class GameRestart {
    internal static void Restart() {
        RestartManager.RequestRestart();
        Application.Quit();
    }

    // Quit without requesting a restart: the external replacer owns the relaunch, and
    // requesting one here would race it by starting the game before the file is replaced.
    internal static void QuitOnly() {
        Application.Quit();
    }
}