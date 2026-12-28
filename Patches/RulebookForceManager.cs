extern alias Game;

using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Messages.Outgoing;
using NeuroSdk.Websocket;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class RulebookChoiceAction : NeuroAction
    {
        private readonly Game::play.day.booth.Paper rules;
        private readonly string pageId;
        private readonly string choiceName;
        private readonly string link;

        public RulebookChoiceAction(Game::play.day.booth.Paper rules, string pageId,
            string choiceName, string link)
        {
            this.rules = rules;
            this.pageId = pageId;
            this.choiceName = choiceName;
            this.link = link;
        }

        public override string Name => ActionNames.Normalize(choiceName);
        protected override string Description => choiceName;
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return RulebookForceManager.CanChoose(rules, pageId, link)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("This rulebook choice is no longer available.");
        }

        protected override void Execute()
        {
            RulebookForceManager.Choose(rules, pageId, link);
        }
    }

    internal static class RulebookForceManager
    {
        private const string HomeForceMessage =
            "You are reading rulebook: home page. Choose page to read";

        private static ActionWindow currentWindow;
        private static GameObject windowHost;
        private static Game::play.day.booth.Booth activeBooth;
        private static Game::play.day.booth.Paper activeRules;
        private static int activeDayId = -1;
        private static string activePageId;
        private static bool sessionActive;
        private static bool closeRequested;
        private static bool inspectionRequested;
        private static int choiceGeneration;
        private const string InspectionLink = "#mod-inspection-mode";

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackRulebookPage(Game::play.day.booth.Booth __instance)
        {
            if (!sessionActive || inspectionRequested)
                return;

            try
            {
                if (activeBooth == null || activeRules == null ||
                    __instance.Pointer != activeBooth.Pointer ||
                    activeBooth.day?.id != activeDayId || activeRules.deskItem == null)
                {
                    EndSession();
                    return;
                }

                string pageId = activeRules.get_pageId();
                if (pageId == activePageId)
                    return;

                activePageId = pageId;
                EndCurrentWindow();

                if (closeRequested || string.IsNullOrEmpty(pageId))
                {
                    EndSession();
                    return;
                }

                CreatePageForce();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Rulebook page tracking failed: {ex.Message}");
                EndSession();
            }
        }

        public static void OnBookDrawn(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper rules)
        {
            EndSession();
            if (booth?.day == null || rules?.deskItem == null)
                return;

            sessionActive = true;
            activeBooth = booth;
            activeRules = rules;
            activeDayId = booth.day.id;
            activePageId = rules.get_pageId();
            closeRequested = false;
            Plugin.Log.LogInfo($"Rulebook drawn out: page={activePageId}; placement={rules.deskItem.placement}; world={rules.deskItem.worldPos()?.x},{rules.deskItem.worldPos()?.y}.");

            CreatePageForce();
        }

        internal static bool CanChoose(Game::play.day.booth.Paper rules,
            string pageId, string link)
        {
            if (!sessionActive || activeRules == null || rules.Pointer != activeRules.Pointer ||
                activePageId != pageId)
                return false;

            try
            {
                if (rules.get_pageId() != pageId)
                    return false;
                if (link == InspectionLink)
                    return IsInspectionPage(pageId);
                return link == null || FindButtonVisual(rules, link) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void Choose(Game::play.day.booth.Paper rules,
            string pageId, string link)
        {
            if (!CanChoose(rules, pageId, link))
            {
                Plugin.Log.LogWarning("Rulebook choice ignored because the page or choice is no longer active.");
                return;
            }

            if (link == InspectionLink)
            {
                BeginInspectionFromRulebook(rules);
                return;
            }

            if (link == null)
            {
                closeRequested = true;
                var item = rules.deskItem;
                if (item?.get_hasDockPoint() == true)
                {
                    item.returnToDock();
                    Plugin.Log.LogInfo("Rulebook Close book: returned the book to its native dock and ended the force loop.");
                }
                else
                {
                    Plugin.Log.LogInfo("Rulebook Close book: ended the force loop; no native dock is available.");
                }
                ScheduleClose(rules);
                return;
            }

            var visual = FindButtonVisual(rules, link);
            if (visual == null)
            {
                Plugin.Log.LogWarning($"Rulebook button for '{link}' has no visible native visual.");
                ScheduleAfterChoice(rules, pageId);
                return;
            }

            Plugin.Log.LogInfo($"Rulebook {pageId} choice '{link}': clicking {visual.name}.");
            rules.onClick(visual);
            ScheduleAfterChoice(rules, pageId);
        }

        private static Game::app.vis.Visual FindButtonVisual(
            Game::play.day.booth.Paper rules, string link)
        {
            var visuals = rules.deskItem?.innerVisuals;
            if (visuals == null)
                return null;

            Game::app.vis.Visual fallback = null;
            for (int i = 0; i < visuals.length; i++)
            {
                try
                {
                    var visual = ((Il2CppObjectBase)visuals[i]).Cast<Game::app.vis.Visual>();
                    if (visual == null || !visual.visible)
                        continue;
                    var mark = rules.getMarkFromName(visual.name);
                    if (mark?.link != link)
                        continue;
                    if (!string.IsNullOrEmpty(mark.text))
                        return visual;
                    fallback ??= visual;
                }
                catch (Exception)
                {
                }
            }
            return fallback;
        }

        private static void CreatePageForce()
        {
            if (!sessionActive || activeRules == null || closeRequested)
                return;

            string pageId = activeRules.get_pageId();
            if (string.IsNullOrEmpty(pageId) || WebsocketConnection.Instance == null)
            {
                EndSession();
                return;
            }

            if (currentWindow != null &&
                currentWindow.CurrentState != ActionWindow.State.Ended)
                return;

            try
            {
                // Keep normal actions suspended across page-to-page forces. A
                // choice ending its own window must not re-enable them until
                // the complete rulebook session is over.
                ActionSuspension.Suspend();
                if (windowHost == null)
                {
                    windowHost = new GameObject("RulebookForceHost")
                    {
                        hideFlags = HideFlags.HideAndDontSave
                    };
                }

                currentWindow = ActionWindow.Create(windowHost);
                AddNavigationChoices(currentWindow, activeRules, pageId);
                if (IsInspectionPage(pageId))
                {
                    currentWindow.AddAction(new RulebookChoiceAction(activeRules,
                        pageId, "Inspection mode", InspectionLink));
                }
                currentWindow.AddAction(new RulebookChoiceAction(activeRules, pageId,
                    "Close book", null));

                string message = pageId == "home"
                    ? HomeForceMessage
                    : $"You are reading rulebook: {NeuroContext.FriendlyPageName(pageId)} page. Choose page to read";
                string state = GetPageState();
                currentWindow.SetForce(() => false, message, state, true,
                    ActionsForce.Priority.High);
                currentWindow.Register();
                currentWindow.Force();
                Plugin.Log.LogInfo($"Rulebook {pageId} force sent: {message}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not create rulebook {pageId} force: {ex}");
                currentWindow = null;
                ActionSuspension.Resume();
            }
        }

        private static void AddNavigationChoices(ActionWindow window,
            Game::play.day.booth.Paper rules, string pageId)
        {
            var visuals = rules.deskItem?.innerVisuals;
            if (visuals == null)
                return;

            var seenLinks = new HashSet<string>();
            for (int i = 0; i < visuals.length; i++)
            {
                try
                {
                    var visual = ((Il2CppObjectBase)visuals[i]).Cast<Game::app.vis.Visual>();
                    if (visual == null || !visual.visible)
                        continue;

                    var mark = rules.getMarkFromName(visual.name);
                    if (mark == null || string.IsNullOrEmpty(mark.link))
                        continue;

                    string link = mark.link;
                    // Sequential page turning is intentionally not exposed
                    // as a player choice on any rulebook page.
                    if (link == "#next" || link == "#prev")
                        continue;
                    if (!seenLinks.Add(link))
                        continue;

                    string name = FriendlyLinkName(link, mark.text);
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    window.AddAction(new RulebookChoiceAction(rules, pageId, name, link));
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Could not read rulebook navigation visual: {ex.Message}");
                }
            }
        }

        private static string FriendlyLinkName(string link, string markText)
        {
            switch (link)
            {
                case "home": return "Go to homepage";
                case "basic": return "Basic rules";
                case "map": return "Regional map";
                case "booth": return "Booth Info";
                case "docs": return "Documents";
                case "confiscation": return "Confiscation";
                case "region-ob": return "Obristan";
                case "region-an": return "Antegria";
                case "region-re": return "Republia";
                case "region-un": return "United Federation";
                case "region-im": return "Impor";
                case "region-ko": return "Kolechia";
                case "region-ar": return "Arstotzka";
                case "idcard": return "Id Card";
                case "entrypermit": return "Entry Permit";
                case "idsupplement": return "Id Supplement";
                case "accesspermit": return "Access Permit";
                case "workpermit": return "Work Pass";
                case "diplomaticauth": return "Diplomatic Auth.";
                case "asylumgrant": return "Grant of Asylum";
                case "vaccinecert": return "Vaccine Cert.";
                default:
                    return string.IsNullOrWhiteSpace(markText) || markText.StartsWith("$")
                        ? link
                        : markText;
            }
        }

        private static string GetPageState()
        {
            try
            {
                return NeuroContext.RulebookPageState(activeBooth, activeRules);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read rulebook page state: {ex.Message}");
                return null;
            }
        }

        private static bool IsInspectionPage(string pageId)
        {
            return pageId == "basic" ||
                (!string.IsNullOrEmpty(pageId) &&
                 pageId.StartsWith("region-", StringComparison.OrdinalIgnoreCase));
        }

        private static void BeginInspectionFromRulebook(
            Game::play.day.booth.Paper rules)
        {
            var booth = activeBooth;
            if (booth == null)
            {
                EndSession();
                return;
            }

            // Keep the book in the inspection area. Only the rulebook force
            // ends; the native book remains available for inspection facts.
            inspectionRequested = true;
            Plugin.Log.LogInfo("Rulebook Inspection mode: leaving the book open and starting inspection mode.");
            choiceGeneration++;
            int generation = choiceGeneration;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(
                FinishInspectionTransition(booth, rules, generation));
        }

        private static IEnumerator FinishInspectionTransition(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper rules, int generation)
        {
            // Let ActionWindowResponse finish the choice before opening the
            // inspection UI, while leaving the book drawn in place.
            yield return new WaitForSecondsRealtime(0.5f);
            if (generation != choiceGeneration || !sessionActive ||
                !inspectionRequested || activeBooth == null ||
                activeBooth.Pointer != booth.Pointer)
                yield break;

            EndSession();
            InspectionModeManager.StartFromRulebook(booth, rules);
        }

        private static void ScheduleAfterChoice(Game::play.day.booth.Paper rules,
            string pageId)
        {
            choiceGeneration++;
            int generation = choiceGeneration;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(AfterChoice(rules, pageId, generation));
        }

        private static IEnumerator AfterChoice(Game::play.day.booth.Paper rules,
            string pageId, int generation)
        {
            yield return new WaitForSecondsRealtime(0.5f);
            if (generation != choiceGeneration || !sessionActive ||
                activeRules == null || activeRules.Pointer != rules.Pointer ||
                activePageId != pageId)
                yield break;

            // ActionWindow ends after a successful choice. If the native click
            // did not change pages, issue a fresh force for the next choice.
            if (rules.get_pageId() == pageId &&
                (currentWindow == null || currentWindow.CurrentState == ActionWindow.State.Ended))
                CreatePageForce();
        }

        private static void ScheduleClose(Game::play.day.booth.Paper rules)
        {
            choiceGeneration++;
            int generation = choiceGeneration;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(FinishClose(rules, generation));
        }

        private static IEnumerator FinishClose(Game::play.day.booth.Paper rules, int generation)
        {
            // Let ActionWindowResponse process the successful action first; it
            // unregisters and destroys the window after Execute returns.
            yield return new WaitForSecondsRealtime(0.1f);
            if (generation == choiceGeneration && sessionActive &&
                activeRules != null && activeRules.Pointer == rules.Pointer)
                EndSession();
        }

        private static void EnsureCoroutineHost()
        {
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
        }

        private static void EndCurrentWindow()
        {
            if (currentWindow != null &&
                currentWindow.CurrentState != ActionWindow.State.Ended)
                currentWindow.End();
            currentWindow = null;
        }

        private static void EndSession()
        {
            sessionActive = false;
            closeRequested = false;
            inspectionRequested = false;
            choiceGeneration++;
            EndCurrentWindow();
            activeBooth = null;
            activeRules = null;
            activeDayId = -1;
            activePageId = null;
            ActionSuspension.Resume();
        }
    }
}
