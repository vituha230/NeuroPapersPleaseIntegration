namespace PapersPleaseIntegration.Patches
{
    // Temporarily removes the mod's normal player actions while a rulebook
    // or inspection force owns the player's choices. The existing trackers
    // rebuild their actions after Resume; handled/busy state is preserved.
    internal static class ActionSuspension
    {
        internal static bool IsSuspended { get; private set; }

        internal static void Suspend()
        {
            if (IsSuspended)
                return;

            IsSuspended = true;
            DocumentActionManager.Suspend();
            StampActionManager.Suspend();
            GiveBackActionManager.Suspend();
            StartDayActionManager.Suspend();
            ClockActionManager.Suspend();
            RulebookActionManager.Suspend();
            InspectionModeManager.Suspend();
            Plugin.Log.LogInfo("Suspended normal player actions while a forced session is active.");
        }

        internal static void Resume()
        {
            if (!IsSuspended)
                return;

            IsSuspended = false;
            // Start day has no general Booth.update registration pass, so give
            // it an explicit opportunity to restore its appropriate action.
            StartDayActionManager.Resume();
            ClockActionManager.Resume();
            Plugin.Log.LogInfo("Restored normal player actions after the forced session ended.");
        }
    }
}
