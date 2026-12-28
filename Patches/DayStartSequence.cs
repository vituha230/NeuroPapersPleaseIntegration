extern alias Game;

using System;
using System.Collections;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    // Reads the five pages of the movable official bulletin when the desk becomes
    // interactive. Page navigation uses Paper.onClick, just like a player click.
    internal class DayStartSequencePatch
    {
        private static Game::play.day.booth.Paper activePaper;
        private static int activeDayId = -1;
        private static int lastSentPage = -1;
        private static bool running;
        private static bool completed;
        private static bool rulesSent;
        private static bool sequenceStarted;
        private static int generation;
        private static Game::play.day.border.Border activeBorder;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackBulletin(Game::play.day.booth.Booth __instance)
        {
            // The bulletin is not movable/readable until the intro overlay clears.
            if (__instance.introRevealTextEnt?.visible != false ||
                __instance.papers?.length <= 0 || __instance.day == null)
                return;

            var paper = FindBulletin(__instance);
            if (paper == null)
                return;

            bool newPaper = activePaper == null || activePaper.Pointer != paper.Pointer ||
                activeDayId != __instance.day.id;
            if (newPaper)
            {
                activePaper = paper;
                activeDayId = __instance.day.id;
                lastSentPage = -1;
                completed = false;
                running = false;
                rulesSent = false;
                sequenceStarted = false;
                generation++;
                activeBorder = null;
                StartDayActionManager.Reset();
                ActionSuspension.ClearDayEndSuspension();
                Plugin.Log.LogInfo($"Bulletin sequence: found {paper.def?.id} on day {activeDayId}.");
            }

            SendPageIfChanged(__instance, paper);
            if (Plugin.no_inputs)
                sequenceStarted = true;
            TryRegisterAfterManualStorage(__instance);

            if (Plugin.no_bulletin_check)
            {
                completed = true;
                running = false;
                SendDayStartRules(__instance);
                return;
            }

            if (Plugin.no_inputs || completed || running)
                return;

            sequenceStarted = true;
            running = true;
            int sequenceGeneration = ++generation;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(
                RunSequence(__instance, paper, sequenceGeneration));
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "update")]
        [HarmonyPostfix]
        private static void TrackBorder(Game::play.day.border.Border __instance)
        {
            if (activePaper == null || __instance.booth?.day == null ||
                __instance.booth.day.id != activeDayId)
                return;

            activeBorder = __instance;
        }

        private static void TryRegisterAfterManualStorage(Game::play.day.booth.Booth booth)
        {
            if (activePaper == null || activeBorder == null || booth.day == null ||
                activePaper.deskItem == null)
                return;

            if (Plugin.no_bulletin_check)
            {
                SendDayStartRules(booth);
                StartDayActionManager.Register(booth, activeBorder);
                return;
            }

            if (activePaper.deskItem.placement == Game::data.DeskItemPlacement.MOUNT &&
                activePaper.getNextPageIndex() < 0)
            {
                // In manual/no-input mode there is no coroutine to provide the
                // normal completion callback. Do not fire on the initial page
                // before an automatic sequence has had a chance to start.
                if (sequenceStarted && !running)
                {
                    completed = true;
                    SendDayStartRules(booth);
                }
                StartDayActionManager.Register(booth, activeBorder);
            }
        }

        private static Game::play.day.booth.Paper FindBulletin(Game::play.day.booth.Booth booth)
        {
            var node = booth.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (paper.def?.id == "Bulletin")
                        return paper;
                }
                catch (Exception)
                {
                    // A different desk-item type can be in the same list.
                }
                node = node.next;
            }
            return null;
        }

        private static void SendDayStartRules(Game::play.day.booth.Booth booth)
        {
            if (rulesSent || booth?.day == null)
                return;

            rulesSent = true;
            try
            {
                InspectableCatalog.SendRules(booth,
                    appendCheckRulesHint: true, silent: true);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Day-start rules context failed: {ex.Message}");
            }
        }

        private static void SendPageIfChanged(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            int page = paper.get_page();
            if (lastSentPage == page)
                return;

            lastSentPage = page;
            NeuroContext.BulletinPage(booth, paper);
        }

        private static IEnumerator RunSequence(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, int sequenceGeneration)
        {
            if (Plugin.no_bulletin_check)
            {
                completed = true;
                running = false;
                SendDayStartRules(booth);
                StartDayActionManager.Register(booth, activeBorder);
                yield break;
            }

            bool firstPage = true;
            bool lastPage = false;
            bool wantedBulletin = booth.day != null && booth.day.id >= 14;
            int wantedPageIndex = wantedBulletin ? FindWantedPageIndex(paper) : -1;
            bool wantedPageFound = false;
            if (wantedBulletin)
            {
                Plugin.Log.LogInfo(
                    $"Bulletin sequence: day {booth.day.id} wanted-page index={wantedPageIndex}; " +
                    $"pageCount={paper.def?.pages?.length ?? 0}.");
            }

            while (IsCurrent(paper, sequenceGeneration))
            {
                SendPageIfChanged(booth, paper);
                if (wantedBulletin)
                {
                    bool wantedPage = (wantedPageIndex >= 0 &&
                        paper.get_page() == wantedPageIndex) || IsWantedPage(booth, paper);
                    if (wantedPage)
                    {
                        wantedPageFound = true;
                        Plugin.Log.LogInfo(
                            $"Bulletin sequence: stopped on wanted page {paper.get_page()}; " +
                            $"pageId={paper.get_pageId()}; expectedIndex={wantedPageIndex}.");
                        break;
                    }
                }

                int pageCount = paper.nav?.autoGetSequentialPageCount() ?? 0;
                int pageNumber = (paper.autoGetSequentialPageIndex() + 1);
                lastPage = (pageCount > 0 && pageNumber >= pageCount) || paper.getNextPageIndex() < 0;
                if (lastPage)
                    break;

                if (Plugin.no_inputs)
                {
                    running = false;
                    yield break;
                }

                // Give the player time to read each newly displayed page. The
                // first page gets a shorter lead-in; subsequent pages get 3 sec.
                float delay = firstPage ? 1f : 3f;
                firstPage = false;
                yield return new WaitForSecondsRealtime(SequenceDelay(delay));

                if (!IsCurrent(paper, sequenceGeneration))
                    yield break;
                if (Plugin.no_inputs)
                {
                    running = false;
                    yield break;
                }

                int nextPage = paper.getNextPageIndex();
                var nextButton = GetNextButton(paper);
                if (nextPage < 0 || nextButton == null)
                {
                    Plugin.Log.LogWarning("Bulletin sequence: no next-page control is available.");
                    running = false;
                    yield break;
                }

                paper.onClick(nextButton);
                yield return new WaitForSecondsRealtime(0.5f);

                if (!IsCurrent(paper, sequenceGeneration))
                    yield break;
                if (paper.get_page() != nextPage)
                {
                    Plugin.Log.LogWarning(
                        $"Bulletin sequence: page did not advance ({paper.get_page()} != {nextPage}).");
                    running = false;
                    yield break;
                }

                SendPageIfChanged(booth, paper);
            }

            if (!IsCurrent(paper, sequenceGeneration))
                yield break;

            SendPageIfChanged(booth, paper);
            yield return new WaitForSecondsRealtime(SequenceDelay(3f));

            if (!IsCurrent(paper, sequenceGeneration))
                yield break;
            if (Plugin.no_inputs)
            {
                running = false;
                yield break;
            }

            if (wantedBulletin && !wantedPageFound)
            {
                Plugin.Log.LogWarning(
                    "Bulletin sequence: wanted page was not detected; returning the bulletin to its desk storage dock.");
            }

            if (wantedBulletin && wantedPageFound)
            {
                yield return DragWantedBulletin(paper);
            }
            else if (paper.deskItem?.get_hasDockPoint() == true)
            {
                paper.deskItem.returnToDock();
                NeuroContext.Support("You put away the bulletin...");
                Plugin.Log.LogInfo("Bulletin sequence: returned the bulletin to its desk storage dock.");
            }
            else
            {
                Plugin.Log.LogWarning("Bulletin sequence: bulletin has no desk storage dock.");
            }

            completed = true;
            running = false;
            SendDayStartRules(booth);
            StartDayActionManager.Register(booth, activeBorder);
        }

        private static int FindWantedPageIndex(Game::play.day.booth.Paper paper)
        {
            if (paper?.def?.pages == null)
                return -1;

            for (int pageIndex = 0; pageIndex < paper.def.pages.length; pageIndex++)
            {
                try
                {
                    var page = ((Il2CppObjectBase)paper.def.pages[pageIndex]).Cast<Game::data.Page>();
                    if (page?.marks == null)
                        continue;
                    for (int markIndex = 0; markIndex < page.marks.length; markIndex++)
                    {
                        var mark = ((Il2CppObjectBase)page.marks[markIndex]).Cast<Game::data.Mark>();
                        if (IsCriminalMark(mark))
                            return pageIndex;
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning(
                        $"Bulletin sequence: could not inspect page {pageIndex} for wanted criminals: {ex.Message}");
                }
            }
            return -1;
        }

        private static bool IsWantedPage(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            try
            {
                var worldPosition = paper.deskItem?.worldPos();
                if (worldPosition != null &&
                    HasCriminalInspectable(paper.getInspectables(worldPosition)))
                    return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Bulletin sequence: wanted-page inspectable read failed: {ex.Message}");
            }

            try
            {
                var mountPosition = paper.get_mountPos();
                if (mountPosition != null &&
                    HasCriminalInspectable(paper.getInspectables(mountPosition)))
                    return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Bulletin sequence: mount inspectable read failed: {ex.Message}");
            }

            try
            {
                return HasCriminalInspectable(booth.getAllVisibleInspectables(null));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Bulletin sequence: visible inspectable read failed: {ex.Message}");
                return false;
            }
        }

        private static bool IsCriminalMark(Game::data.Mark mark)
        {
            if (mark == null)
                return false;

            if (IsCriminalFact(mark.proxyFactId) || IsCriminalFact(mark.imageName) ||
                IsCriminalFact(mark.text))
                return true;

            try
            {
                return IsCriminalFact(mark.getFactId()) || IsCriminalFact(mark.getProxiedFactId());
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool HasCriminalInspectable(Game::Array inspectables)
        {
            if (inspectables == null)
                return false;

            for (int i = 0; i < inspectables.length; i++)
            {
                try
                {
                    var inspectable = ((Il2CppObjectBase)inspectables[i])
                        .Cast<Game::play.day.booth.Inspectable>();
                    if (IsCriminalFact(inspectable?.factPath))
                        return true;
                }
                catch (Exception)
                {
                    // Ignore non-inspectable entries in the native array.
                }
            }
            return false;
        }

        private static bool IsCriminalFact(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string[] parts = value.Trim().TrimStart('$').Split('/');
            foreach (string part in parts)
            {
                if (!part.StartsWith("Criminal", StringComparison.OrdinalIgnoreCase))
                    continue;
                string suffix = part.Substring("Criminal".Length);
                if (suffix.Length > 0 && int.TryParse(suffix, out _))
                    return true;
            }
            return false;
        }

        private static IEnumerator DragWantedBulletin(Game::play.day.booth.Paper paper)
        {
            var item = paper?.deskItem;
            if (item == null)
            {
                Plugin.Log.LogWarning("Bulletin sequence: wanted bulletin desk item is unavailable.");
                yield break;
            }

            while (DocumentActionManager.IsDragInProgress || item.dragging || item.autoIsAnimating())
                yield return null;

            var start = item.autoUnclippedCenter();
            var target = new Game::app.vis.PointData(582, 206);
            if (start == null)
            {
                Plugin.Log.LogWarning("Bulletin sequence: wanted bulletin has no draggable center.");
                yield break;
            }

            Plugin.Log.LogInfo(
                $"Bulletin sequence: dragging wanted bulletin from {start.x},{start.y} to {target.x},{target.y}.");
            var dragRoutine = DocumentActionManager.DragWithNativeReact(item, start, target);
            while (true)
            {
                object current;
                bool moved;
                try
                {
                    moved = dragRoutine.MoveNext();
                    current = moved ? dragRoutine.Current : null;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Bulletin sequence: wanted bulletin drag failed: {ex.Message}");
                    break;
                }
                if (!moved)
                    break;
                yield return current;
            }
            (dragRoutine as IDisposable)?.Dispose();

            if (!DocumentActionManager.nativeDragSucceeded)
                Plugin.Log.LogWarning("Bulletin sequence: wanted bulletin drag did not complete.");
            else
                Plugin.Log.LogInfo("Bulletin sequence: wanted bulletin dragged to the inspection counter position.");
        }

        private static Game::app.vis.Visual GetNextButton(Game::play.day.booth.Paper paper)
        {
            var visuals = paper.deskItem?.innerVisuals;
            if (visuals == null || visuals.length == 0)
                return null;

            // The game puts the next-page button at the end of innerVisuals;
            // its position/name changes as the number of page marks changes.
            return ((Il2CppObjectBase)visuals[visuals.length - 1]).Cast<Game::app.vis.Visual>();
        }

        private static bool IsCurrent(Game::play.day.booth.Paper paper, int sequenceGeneration)
        {
            return sequenceGeneration == generation && activePaper != null &&
                activePaper.Pointer == paper.Pointer;
        }

        private static float SequenceDelay(float normalDelay)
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
