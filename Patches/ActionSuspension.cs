namespace PapersPleaseIntegration.Patches
{
    // Temporarily removes the mod's normal player actions while a rulebook,
    // inspection force, or native border event owns the player's choices.
    // The existing trackers rebuild their actions after Resume; handled/busy
    // state is preserved.
    internal static class ActionSuspension
    {
        private static bool forcedSessionSuspended;
        private static bool eventSuspended;
        private static bool dayEndSuspended;

        internal static bool IsSuspended => forcedSessionSuspended || eventSuspended || dayEndSuspended;

        internal static void Suspend()
        {
            if (forcedSessionSuspended)
                return;

            forcedSessionSuspended = true;
            SuspendAll();
        }

        internal static void Resume()
        {
            if (!forcedSessionSuspended)
                return;

            forcedSessionSuspended = false;
            RestoreIfNeeded();
        }

        internal static void SetEventSuspended(bool suspended)
        {
            if (eventSuspended == suspended)
                return;

            eventSuspended = suspended;
            if (suspended)
                SuspendAll();
            else
                RestoreIfNeeded();
        }

        internal static void SetDayEndSuspended(bool suspended)
        {
            if (dayEndSuspended == suspended)
                return;

            dayEndSuspended = suspended;
            if (suspended)
                SuspendAll();
            else
                RestoreIfNeeded();
        }

        // The next day's bulletin is the boundary where normal registration
        // resumes. Clear the flag without restoring the previous day's actions;
        // the day-start sequence and Booth trackers register the new day's set.
        internal static void ClearDayEndSuspension()
        {
            dayEndSuspended = false;
        }

        private static void SuspendAll()
        {
            DocumentActionManager.Suspend();
            StampActionManager.Suspend();
            DetainActionManager.Suspend();
            FingerprintActionManager.Suspend();
            SearchActionManager.Suspend();
            PhotoActionManager.Suspend();
            EzicActionManager.Suspend();
            EzicCodeKeyActionManager.Suspend();
            InvestigatorActionManager.Suspend();
            BusinessCardActionManager.Suspend();
            PlaqueActionManager.Suspend();
            GiveBackActionManager.Suspend();
            StartDayActionManager.Suspend();
            ClockActionManager.Suspend();
            SpeechLogActionManager.Suspend();
            RulebookActionManager.Suspend();
            InspectionModeManager.Suspend();
            Plugin.Log.LogInfo("Suspended normal player actions while a forced session, border event, or day-end screen is active.");
        }

        private static void RestoreIfNeeded()
        {
            if (IsSuspended)
                return;

            // Start day has no general Booth.update registration pass, so give
            // it an explicit opportunity to restore its appropriate action.
            StartDayActionManager.Resume();
            ClockActionManager.Resume();
            Plugin.Log.LogInfo("Restored normal player actions after the forced session, border event, or day-end screen ended.");
        }
    }
}
