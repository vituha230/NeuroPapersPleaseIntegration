extern alias Game;

using System.Collections;
using HarmonyLib;
using UnityEngine;
using Il2CppInterop.Runtime.InteropTypes;

namespace PapersPleaseIntegration.Patches
{
    internal class AutoStartPatch
    {
        private static bool titleStarted;
        private static bool loadStarted;
        private static bool introStarted;
        private static bool newsStarted;
        private static bool confirmationStarted;
        private static bool introDone;

        // Context tracking is independent of the automatic-input flags so that
        // no_inputs can also be used while the player navigates manually.
        private static Game::play.screen.Intro contextIntro;
        private static int contextPageIndex = -1;
        private static Game::play.screen.Confirm contextConfirm;
        private static string contextConfirmationText;
        private static Game::play.screen.NewsScreen contextNews;
        private static int contextNewsDayId = -1;
        private static Game::play.screen.DayScreen contextDay;
        private static int contextDayId = -1;

        [HarmonyPatch(typeof(Game::play.screen.TitleScreen), "update")]
        [HarmonyPostfix]
        private static void StartTitleSequence(Game::play.screen.TitleScreen __instance)
        {
            if (Plugin.no_inputs || titleStarted || __instance.menu == null)
                return;

            var story = __instance.menu.getButton("story");
            if (story == null || !story.buttonVisible)
                return;

            titleStarted = true;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(ClickStory(__instance));
        }

        private static IEnumerator ClickStory(Game::play.screen.TitleScreen title)
        {
            if (!Plugin.debug_mode)
            {
                // In normal mode, wait for the title menu to finish rising.
                while (title.rising)
                    yield return null;

                yield return new WaitForSecondsRealtime(1f);
                Plugin.Log.LogInfo("Title menu finished rising; clicking story.");
            }
            else
            {
                Plugin.Log.LogInfo("Debug mode: clicking story without waiting for the title menu.");
            }

            if (!Plugin.no_inputs)
                title.menu_onClick("story");
        }

        [HarmonyPatch(typeof(Game::play.screen.LoadScreen), "update")]
        [HarmonyPostfix]
        private static void StartLoadSequence(Game::play.screen.LoadScreen __instance)
        {
            if (__instance.confirm != null && __instance.confirmingSaveNode != null)
            {
                SendConfirmationContext(__instance.confirm);
                if (!Plugin.no_inputs)
                    StartConfirmationSequence(__instance);
                return;
            }

            if (Plugin.no_inputs || loadStarted || __instance.loadButtons == null ||
                __instance.loadButtons.length == 0)
                return;

            var save = FindContinueGame(__instance);
            if (save == null)
                return;

            loadStarted = true;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(ClickContinueGame(save));
        }

        private static void StartConfirmationSequence(Game::play.screen.LoadScreen screen)
        {
            if (confirmationStarted || screen.confirm == null)
                return;

            var continueButton = FindContinueButton(screen.confirm);
            if (continueButton == null)
                return;

            confirmationStarted = true;
            Plugin.Log.LogInfo(
                $"Confirmation: clicking {continueButton.id} ({continueButton.text?.text}).");
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(
                ClickConfirmationContinue(screen.confirm, continueButton));
        }

        private static Game::play.ui.Button FindContinueButton(Game::play.screen.Confirm confirm)
        {
            var buttons = confirm.buttons;
            if (buttons == null)
                return null;

            for (int i = 0; i < buttons.length; i++)
            {
                var value = buttons[i];
                if (value == null)
                    continue;

                var button = ((Il2CppObjectBase)value).Cast<Game::play.ui.Button>();
                string text = button.text?.text;
                if (string.Equals(button.id, "continue", System.StringComparison.OrdinalIgnoreCase) ||
                    (text != null && text.IndexOf(
                        "continue", System.StringComparison.OrdinalIgnoreCase) >= 0))
                    return button;
            }

            return null;
        }

        private static void SendConfirmationContext(Game::play.screen.Confirm confirm)
        {
            string text = confirm.messageTextField?.text;
            if (string.IsNullOrWhiteSpace(text))
                return;

            if (contextConfirm != null && contextConfirm.Pointer == confirm.Pointer &&
                contextConfirmationText == text)
                return;

            contextConfirm = confirm;
            contextConfirmationText = text;
            NeuroContext.Confirmation(confirm);
        }

        private static IEnumerator ClickConfirmationContinue(
            Game::play.screen.Confirm confirm, Game::play.ui.Button continueButton)
        {
            yield return new WaitForSecondsRealtime(ClickDelay(2f));
            if (!Plugin.no_inputs)
            {
                confirm.button_onClick(continueButton);
                Plugin.Log.LogInfo("Confirmation Continue button clicked.");
            }
        }

        private static Game::play.screen.LoadButton FindContinueGame(Game::play.screen.LoadScreen screen)
        {
            Game::play.screen.LoadButton latestSave = null;
            Game::play.screen.LoadButton debugSave = null;
            Game::play.screen.LoadButton newGame = null;
            int latestDay = -1;
            int requestedDay = Plugin.debug_start_day;
            var availableDays = new System.Collections.Generic.List<int>();

            for (int i = 0; i < screen.loadButtons.length; i++)
            {
                var value = screen.loadButtons[i];
                var loadButton = ((Il2CppObjectBase)value).Cast<Game::play.screen.LoadButton>();
                var header = loadButton.saveNode?.header;
                if (header == null)
                    continue;

                if (header.id == "NEW")
                {
                    newGame = loadButton;
                    continue;
                }

                availableDays.Add(header.day);
                if (requestedDay > 0 && header.day == requestedDay &&
                    (debugSave == null ||
                     (loadButton.saveNode.latest && !debugSave.saveNode.latest)))
                    debugSave = loadButton;

                bool isLatest = loadButton.saveNode.latest;
                bool betterLatest = latestSave == null ||
                    header.day > latestDay ||
                    (header.day == latestDay && isLatest && !latestSave.saveNode.latest);

                if (betterLatest)
                {
                    latestSave = loadButton;
                    latestDay = header.day;
                }
            }

            if (debugSave != null)
            {
                Plugin.Log.LogInfo(
                    $"Debug start day {requestedDay}: selecting save {debugSave.saveNode.header.id} " +
                    $"instead of latest day {latestDay}; available days={string.Join(",", availableDays)}.");
                return debugSave;
            }

            if (requestedDay == 1)
            {
                if (newGame != null)
                {
                    Plugin.Log.LogInfo(
                        $"Debug start day 1 was not found; available days={string.Join(",", availableDays)}. " +
                        "Starting a new game.");
                    return newGame;
                }

                // Never silently continue a later save when day 1 was
                // requested but is not available.
                Plugin.Log.LogWarning(
                    $"Debug start day 1 was not found and no NEW button is available; " +
                    $"available days={string.Join(",", availableDays)}.");
                return null;
            }

            if (latestSave != null)
            {
                if (requestedDay > 0)
                    Plugin.Log.LogWarning(
                        $"Debug start day {requestedDay} was not found; available days={string.Join(",", availableDays)}. " +
                        $"Continuing latest save day {latestDay}.");
                Plugin.Log.LogInfo(
                    $"Continuing save {latestSave.saveNode.header.id}, day {latestDay}.");
                return latestSave;
            }

            if (newGame != null)
                Plugin.Log.LogInfo("No existing save found; starting NEW.");

            return newGame;
        }

        private static IEnumerator ClickContinueGame(Game::play.screen.LoadButton save)
        {
            yield return new WaitForSecondsRealtime(ClickDelay(2f));
            if (!Plugin.no_inputs)
                save.button_onClick(save.button);
        }

        [HarmonyPatch(typeof(Game::play.screen.IntroScreen), "intro_onDone")]
        [HarmonyPrefix]
        private static void MarkIntroDone()
        {
            // Stop clicking after the game reports that the intro is complete.
            introDone = true;
        }

        [HarmonyPatch(typeof(Game::play.screen.Intro), "update")]
        [HarmonyPostfix]
        private static void StartIntroSequence(Game::play.screen.Intro __instance)
        {
            if (!__instance.visible || __instance.textField?.label == null)
                return;

            SendIntroContext(__instance);

            if (Plugin.no_inputs || introStarted || introDone || __instance.nexButton == null ||
                !__instance.nexButton.buttonVisible)
                return;

            introStarted = true;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(AdvanceIntro(__instance));
        }

        private static void SendIntroContext(Game::play.screen.Intro intro)
        {
            string text = intro.textField?.label?.text;
            if (string.IsNullOrWhiteSpace(text))
                return;

            if (contextIntro != null && contextIntro.Pointer == intro.Pointer &&
                contextPageIndex == intro.pageIndex)
                return;

            contextIntro = intro;
            contextPageIndex = intro.pageIndex;
            Plugin.Log.LogInfo(
                $"Intro page trace: pointer={intro.Pointer}; page={intro.pageIndex}; " +
                $"pages={intro.pages?.length ?? -1}; nextVisible={intro.nexButton?.buttonVisible}; " +
                $"allowSkip={intro.allowSkip}; visible={intro.visible}; parentNull={intro.parent == null}.");
            NeuroContext.Intro(intro);
        }

        private static IEnumerator AdvanceIntro(Game::play.screen.Intro intro)
        {
            try
            {
                // Do not use a fixed iteration budget here. Waiting for the
                // native NEXT button to appear consumes iterations, and a
                // short budget can expire before the last intro pages.
                while (!Plugin.no_inputs && !introDone && intro.visible && intro.parent != null)
                {
                    yield return new WaitForSecondsRealtime(ClickDelay(1.5f));

                    if (Plugin.no_inputs || introDone || !intro.visible || intro.parent == null)
                        yield break;

                    if (intro.nexButton == null || !intro.nexButton.buttonVisible)
                        continue;

                    int clickedPage = intro.pageIndex;
                    intro.nexButton_onClick(intro.nexButton);
                    Plugin.Log.LogInfo(
                        $"Intro NEXT clicked: pointer={intro.Pointer}; page={clickedPage}.");
                }
            }
            finally
            {
                // A later Intro.update can start a fresh coroutine if the
                // native screen is still present but NEXT was not ready.
                introStarted = false;
            }
        }

        [HarmonyPatch(typeof(Game::play.screen.GameScreen), "update")]
        [HarmonyPostfix]
        private static void TrackDayScreen(Game::play.screen.GameScreen __instance)
        {
            Game::play.screen.DayScreen screen;
            try
            {
                screen = ((Il2CppObjectBase)__instance).Cast<Game::play.screen.DayScreen>();
            }
            catch (System.Exception)
            {
                return;
            }

            TrackDayContext(screen);
        }

        private static void TrackDayContext(Game::play.screen.DayScreen screen)
        {
            if (screen.day == null)
                return;

            if (contextDay == null || contextDay.Pointer != screen.Pointer ||
                contextDayId != screen.day.id)
            {
                contextDay = screen;
                contextDayId = screen.day.id;
                NeuroContext.DayStart(screen);
            }
        }

        [HarmonyPatch(typeof(Game::play.screen.NewsScreen), "update")]
        [HarmonyPostfix]
        private static void StartNewsSequence(Game::play.screen.NewsScreen __instance)
        {
            if (__instance.goButton == null || !__instance.goButton.buttonVisible)
                return;

            SendNewsContext(__instance);

            if (Plugin.no_inputs || newsStarted)
                return;

            newsStarted = true;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(ClickNewsGo(__instance));
        }

        private static void SendNewsContext(Game::play.screen.NewsScreen screen)
        {
            if (screen.day == null || screen.day.news?.articles == null)
                return;

            if (contextNews != null && contextNews.Pointer == screen.Pointer &&
                contextNewsDayId == screen.day.id)
                return;

            contextNews = screen;
            contextNewsDayId = screen.day.id;
            // A new newspaper after sleep is a new autostart step. The first
            // newspaper of the game must not leave newsStarted set forever.
            newsStarted = false;
            NeuroContext.Newspaper(screen);
        }

        private static IEnumerator ClickNewsGo(Game::play.screen.NewsScreen screen)
        {
            yield return new WaitForSecondsRealtime(ClickDelay(2f));
            if (!Plugin.no_inputs)
            {
                screen.goButton_onClick(screen.goButton);
                NeuroContext.Support("You walk to work...");
                Plugin.Log.LogInfo("Walk to work clicked; the day-start screen should now be active.");
            }
        }

        private static float ClickDelay(float normalDelay)
        {
            return Plugin.debug_mode ? 0.5f : normalDelay;
        }

        private static void EnsureCoroutineHost()
        {
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
        }
    }
}
