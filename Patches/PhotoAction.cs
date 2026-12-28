extern alias Game;

using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Websocket;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class PhotoAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper paper;

        public PhotoAction(Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            this.booth = booth;
            this.paper = paper;
        }

        public override string Name => ActionNames.Normalize("Check other side of the photo");
        protected override string Description => "Turn the photo to its other side.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return PhotoActionManager.CanFlip(booth, paper)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("The other side of the photo is not currently available.");
        }

        protected override void Execute()
        {
            PhotoActionManager.Start(booth, paper);
        }
    }

    internal static class PhotoActionManager
    {
        private const string PhotoContextText = "You get a photoscan of traveller";
        private const string CleanContextText = "... nothing suspicious is visible";
        private const string InitialCleanContextText =
            CleanContextText + ", but need to check the other side";
        private const string ContrabandContextText = "You see something illegal on the photo...";

        private sealed class PhotoObservation
        {
            public IntPtr PaperPointer;
            public int DayId = -1;
            public IntPtr TravelerPointer;
            public int LastPage = int.MinValue;
            public string LastPageId;
            public bool InitialContextSent;
        }

        private sealed class PhotoAssessment
        {
            public int Page;
            public string PageId;
            public string Side;
            public bool HasContraband;
        }

        private static PhotoAction registeredAction;
        private static IntPtr registeredPaperPointer = IntPtr.Zero;
        private static int registeredDayId = -1;
        private static IntPtr registeredTravelerPointer = IntPtr.Zero;

        private static int observedDayId = -1;
        private static IntPtr observedTravelerPointer = IntPtr.Zero;
        private static readonly Dictionary<IntPtr, PhotoObservation> observations = new();

        private static Game::play.day.booth.Paper busyPaper;
        private static IntPtr busyPaperPointer = IntPtr.Zero;
        private static int busyDayId = -1;
        private static int busyFromPage = int.MinValue;
        private static string busyFromPageId;
        private static DateTime busyUntil = DateTime.MinValue;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackPhotoAction(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                Unregister();
                return;
            }

            ResetIfNeeded(booth);
            UpdateBusyState(booth);

            IntPtr travelerPointer = GetTravelerPointer(booth);
            var photo = FindPhoto(booth);
            bool suspended = ActionSuspension.IsSuspended ||
                GiveBackActionManager.IsAwaitingNextTraveler;

            if (photo != null && IsCounterReady(photo) && !suspended)
                TrackContraband(booth, photo);

            if (suspended || IsBusy || photo == null || !CanFlip(booth, photo))
            {
                Unregister();
                return;
            }

            if (registeredAction != null && registeredDayId == booth.day.id &&
                registeredPaperPointer == photo.Pointer &&
                registeredTravelerPointer == travelerPointer)
                return;

            Unregister();
            if (WebsocketConnection.Instance == null)
                return;

            registeredAction = new PhotoAction(booth, photo);
            NeuroActionHandler.RegisterActions(registeredAction);
            registeredPaperPointer = photo.Pointer;
            registeredDayId = booth.day.id;
            registeredTravelerPointer = travelerPointer;
            Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}'.");
        }

        private static void ResetIfNeeded(Game::play.day.booth.Booth booth)
        {
            int dayId = booth.day.id;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            if (observedDayId != dayId)
            {
                observedDayId = dayId;
                observedTravelerPointer = IntPtr.Zero;
                ClearBusy();
                Unregister();
            }

            if (observedTravelerPointer != travelerPointer)
            {
                observedTravelerPointer = travelerPointer;
                ClearBusy();
                Unregister();
            }
        }

        private static bool IsBusy => busyPaperPointer != IntPtr.Zero &&
            DateTime.UtcNow < busyUntil;

        private static void UpdateBusyState(Game::play.day.booth.Booth booth)
        {
            if (busyPaperPointer == IntPtr.Zero)
                return;

            if (busyPaper == null || busyDayId != booth.day.id ||
                busyPaper.Pointer != busyPaperPointer || DateTime.UtcNow >= busyUntil)
            {
                ClearBusy();
                return;
            }

            try
            {
                var item = busyPaper.deskItem;
                bool animating = item != null && item.autoIsAnimating();
                bool pageChanged = busyPaper.get_page() != busyFromPage ||
                    !string.Equals(busyPaper.get_pageId(), busyFromPageId, StringComparison.Ordinal);
                if (!animating && pageChanged)
                    ClearBusy();
            }
            catch (Exception)
            {
                ClearBusy();
            }
        }

        private static void ClearBusy()
        {
            busyPaper = null;
            busyPaperPointer = IntPtr.Zero;
            busyDayId = -1;
            busyFromPage = int.MinValue;
            busyFromPageId = null;
            busyUntil = DateTime.MinValue;
        }

        internal static bool CanFlip(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (booth?.day == null || paper == null || ActionSuspension.IsSuspended ||
                GiveBackActionManager.IsAwaitingNextTraveler || IsBusy ||
                busyPaperPointer == paper.Pointer || !IsCounterReady(paper))
                return false;

            try
            {
                var item = paper.deskItem;
                if (item.dragging || item.get_isGiving() || item.get_isHiding() ||
                    item.autoIsAnimating())
                    return false;

                return HasOtherSide(paper);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Photo availability check failed: {ex.Message}");
                return false;
            }
        }

        internal static void Start(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (!CanFlip(booth, paper))
                return;

            var turnButton = GetTurnButton(paper);
            if (turnButton == null)
            {
                Plugin.Log.LogWarning("Photo flip: no native inner-page turn button is available.");
                return;
            }

            busyPaper = paper;
            busyPaperPointer = paper.Pointer;
            busyDayId = booth.day.id;
            busyFromPage = paper.get_page();
            busyFromPageId = paper.get_pageId();
            busyUntil = DateTime.UtcNow.AddSeconds(1.5);
            Unregister();

            try
            {
                // Paper.onClick is the same native path used by the bulletin's
                // next-page button; it also runs the photo's page-turn logic.
                paper.onClick(turnButton);
                Plugin.Log.LogInfo(
                    $"Photo flip invoked through native button '{turnButton.name}'; " +
                    $"day={booth.day.id}; paper={paper.idWithIndex}; fromPage={busyFromPage}.");
            }
            catch (Exception ex)
            {
                ClearBusy();
                Plugin.Log.LogWarning($"Could not invoke the native photo turn button: {ex}");
            }
        }

        private static bool HasOtherSide(Game::play.day.booth.Paper paper)
        {
            if (paper.getNextPageIndex() >= 0 || paper.getPrevPageIndex() >= 0)
                return true;

            // Some photo definitions use explicit front/back links instead of
            // sequential page navigation. Accept either native link form.
            return HasLink(paper, "back") || HasLink(paper, "#back") ||
                HasLink(paper, "front") || HasLink(paper, "#front");
        }

        private static Game::app.vis.Visual GetTurnButton(Game::play.day.booth.Paper paper)
        {
            var visuals = paper.deskItem?.innerVisuals;
            if (visuals == null || visuals.length == 0)
                return null;

            bool next = paper.getNextPageIndex() >= 0;
            bool previous = paper.getPrevPageIndex() >= 0;
            string side = GetPhotoSide(paper, paper.get_pageId(), new List<string>());
            if (string.Equals(side, "front", StringComparison.OrdinalIgnoreCase))
            {
                next = true;
                previous = false;
            }
            else if (string.Equals(side, "back", StringComparison.OrdinalIgnoreCase))
            {
                next = false;
                previous = true;
            }
            else if (!next && !previous)
            {
                next = HasLink(paper, "back") || HasLink(paper, "#back");
                previous = !next && (HasLink(paper, "front") || HasLink(paper, "#front"));
            }

            // The native page navigation control is at the end of innerVisuals
            // (the bulletin sequence relies on the same layout). Prefer a named
            // turn control when one is present, but retain that native fallback.
            for (int i = visuals.length - 1; i >= 0; i--)
            {
                var visual = ((Il2CppObjectBase)visuals[i]).Cast<Game::app.vis.Visual>();
                string name = visual?.name ?? string.Empty;
                if (next && (name.IndexOf("next", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0))
                    return visual;
                if (previous && (name.IndexOf("prev", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("front", StringComparison.OrdinalIgnoreCase) >= 0))
                    return visual;
            }

            return ((Il2CppObjectBase)visuals[visuals.length - 1]).Cast<Game::app.vis.Visual>();
        }

        private static bool HasLink(Game::play.day.booth.Paper paper, string link)
        {
            try
            {
                return paper.testHasLink(link);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Search calls this when the native Photo arrives. The initial message
        // contains the current side's result, so it does not need a second,
        // potentially contradictory contraband-only message.
        internal static string GetPhotoscanContext(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (booth?.day == null || paper == null || ActionSuspension.IsSuspended ||
                GiveBackActionManager.IsAwaitingNextTraveler || !IsCounterReady(paper))
                return null;
            var observation = GetObservation(booth, paper);
            if (observation.InitialContextSent)
                return null;
            if (!TryEvaluatePhoto(booth, paper, out var assessment))
                return null;

            observation.LastPage = assessment.Page;
            observation.LastPageId = assessment.PageId;
            observation.InitialContextSent = true;
            string detail = assessment.HasContraband
                ? ContrabandContextText
                : InitialCleanContextText;
            Plugin.Log.LogInfo(
                $"Photoscan initial context prepared; day={booth.day.id}; side={assessment.Side}; " +
                $"contraband={assessment.HasContraband}.");
            return PhotoContextText + "\n" + detail;
        }

        private static void TrackContraband(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            // The initial photoscan message is emitted by SearchActionManager
            // after GetPhotoscanContext succeeds. Until then, do not emit a
            // separate hint for the same page.
            var observation = GetObservation(booth, paper);
            if (!observation.InitialContextSent)
                return;

            int page;
            string pageId;
            try
            {
                page = paper.get_page();
                pageId = paper.get_pageId();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Photo page read failed: {ex.Message}");
                return;
            }

            if (observation.LastPage == page &&
                string.Equals(observation.LastPageId, pageId, StringComparison.Ordinal))
                return;

            if (!TryEvaluatePhoto(booth, paper, out var assessment))
                return;

            observation.LastPage = assessment.Page;
            observation.LastPageId = assessment.PageId;

            // Every actual page change gets a fresh hint. In particular, do
            // not suppress a clean side or a previously seen contraband side:
            // the player may turn back and forth as often as they want.
            string hint = assessment.HasContraband ? ContrabandContextText : CleanContextText;
            Plugin.Log.LogInfo(
                $"Photoscan side context sent; day={booth.day.id}; page={assessment.Page}; " +
                $"side={assessment.Side}; contraband={assessment.HasContraband}.");
            NeuroContext.Support(hint, false);
        }

        private static bool TryEvaluatePhoto(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, out PhotoAssessment assessment)
        {
            assessment = null;
            int page;
            string pageId;
            try
            {
                page = paper.get_page();
                pageId = paper.get_pageId();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Photo page read failed: {ex.Message}");
                return false;
            }

            try
            {
                // Do not read a mixture of the old and new page while the
                // native turn animation is still rebuilding inner visuals.
                if (paper.deskItem?.autoIsAnimating() == true)
                    return false;
            }
            catch (Exception)
            {
                return false;
            }

            // A page can be visible before its inner visuals have been built.
            // Wait for the native page rather than treating an empty array as
            // proof that there is no contraband.
            if (paper.deskItem?.innerVisuals == null || paper.deskItem.innerVisuals.length == 0)
                return false;

            var paths = new List<string>();
            var pathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool inspectableContraband = false;
            string worldPositionDescription = "unavailable";

            void AddInspectables(Game::Array array, bool photoOnly)
            {
                if (array == null)
                    return;
                for (int i = 0; i < array.length; i++)
                {
                    try
                    {
                        var inspectable = ((Il2CppObjectBase)array[i])
                            .Cast<Game::play.day.booth.Inspectable>();
                        string path = inspectable?.factPath;
                        if (string.IsNullOrWhiteSpace(path))
                            continue;
                        if (photoOnly &&
                            !path.StartsWith("Photo", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (pathSet.Add(path))
                            paths.Add(path);
                        if (path.IndexOf("contraband", StringComparison.OrdinalIgnoreCase) >= 0)
                            inspectableContraband = true;
                    }
                    catch (Exception)
                    {
                        // Ignore a non-inspectable entry in the native array.
                    }
                }
            }

            // get_mountPos is the dock/mount position, not necessarily the
            // counter position. Paper.getInspectables needs the actual world
            // position used by the visible desk item to expose inner objects.
            try
            {
                var worldPosition = paper.deskItem?.worldPos();
                if (worldPosition != null)
                {
                    worldPositionDescription = $"{worldPosition.x},{worldPosition.y}";
                    AddInspectables(paper.getInspectables(worldPosition), false);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Photo counter inspectable read failed: {ex.Message}");
            }

            // Keep the old mount-position path as a fallback for papers that
            // are temporarily mounted rather than on the counter.
            if (paths.Count <= 1)
            {
                try
                {
                    var mountPosition = paper.get_mountPos();
                    if (mountPosition != null)
                        AddInspectables(paper.getInspectables(mountPosition), false);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Photo mount inspectable read failed: {ex.Message}");
                }
            }

            // The booth's visible-inspection list can contain contraband
            // objects even when the paper-level call returns only its root.
            try
            {
                AddInspectables(booth.getAllVisibleInspectables(null), true);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Photo visible inspectable read failed: {ex.Message}");
            }

            string side = GetPhotoSide(paper, pageId, paths);
            var nativeLocations = GetNativeContrabandLocations(booth, paper);
            bool nativeContraband = side != null && nativeLocations.Exists(location =>
                LocationMatchesSide(location, side));

            // Without a side, a clean result would be ambiguous: contraband
            // could be on the hidden side. A contraband inspectable itself is
            // still sufficient evidence to report.
            if (side == null && !inspectableContraband)
                return false;

            assessment = new PhotoAssessment
            {
                Page = page,
                PageId = pageId,
                Side = side,
                HasContraband = inspectableContraband || nativeContraband
            };
            Plugin.Log.LogInfo(
                $"Photo objects: paper={paper.idWithIndex}; page={page}; pageId={pageId}; " +
                $"side={side ?? "unknown"}; position={worldPositionDescription}; paths={string.Join(",", paths)}; " +
                $"contrabandInspectable={inspectableContraband}; nativeContraband={nativeContraband}; " +
                $"nativeLocations={string.Join(",", nativeLocations)}.");
            return true;
        }

        private static PhotoObservation GetObservation(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            IntPtr paperPointer = paper.Pointer;
            int dayId = booth.day.id;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            if (!observations.TryGetValue(paperPointer, out var observation) ||
                observation.PaperPointer != paperPointer || observation.DayId != dayId ||
                observation.TravelerPointer != travelerPointer)
            {
                observation = new PhotoObservation
                {
                    PaperPointer = paperPointer,
                    DayId = dayId,
                    TravelerPointer = travelerPointer
                };
                observations[paperPointer] = observation;
            }
            return observation;
        }

        private static string GetPhotoSide(Game::play.day.booth.Paper paper,
            string pageId, List<string> paths)
        {
            string resolvedPageId = GetPageDefinitionId(paper) ?? pageId;
            if (!string.IsNullOrWhiteSpace(resolvedPageId))
            {
                if (resolvedPageId.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    resolvedPageId.IndexOf("front", StringComparison.OrdinalIgnoreCase) < 0)
                    return "back";
                if (resolvedPageId.IndexOf("front", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    resolvedPageId.IndexOf("back", StringComparison.OrdinalIgnoreCase) < 0)
                    return "front";
            }

            bool hasFront = false;
            bool hasBack = false;
            foreach (string path in paths)
            {
                hasFront |= path.IndexOf("front", StringComparison.OrdinalIgnoreCase) >= 0;
                hasBack |= path.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            if (hasFront != hasBack)
                return hasBack ? "back" : "front";

            // If no side is present in the page id or inspectable paths, a
            // native turn link still tells us which side is currently shown.
            bool backLink = HasLink(paper, "back") || HasLink(paper, "#back");
            bool frontLink = HasLink(paper, "front") || HasLink(paper, "#front");
            if (backLink != frontLink)
                return backLink ? "front" : "back";
            return null;
        }

        private static string GetPageDefinitionId(Game::play.day.booth.Paper paper)
        {
            try
            {
                int pageIndex = paper.get_page();
                var pages = paper.def?.pages;
                if (pages == null || pageIndex < 0 || pageIndex >= pages.length)
                    return null;
                var page = ((Il2CppObjectBase)pages.__get(pageIndex)).Cast<Game::data.Page>();
                return string.IsNullOrWhiteSpace(page?.id) ? null : page.id;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static List<string> GetNativeContrabandLocations(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            var locations = new List<string>();
            var traveler = paper?.boothEnv?.traveler ?? booth?.engine?.env?.traveler ??
                booth?.travelerEnt?.traveler;
            var map = traveler?.contrabands;
            if (map?._keys == null || map.vals == null)
                return locations;

            for (int i = 0; i < map._keys.Length && i < map.vals.Length; i++)
            {
                string key = map._keys[i];
                string location = key;
                if (map.vals[i] is Il2CppObjectBase nativeObject)
                {
                    if (nativeObject is Il2CppSystem.String nativeString)
                    {
                        location = nativeString;
                    }
                    else
                    {
                        try
                        {
                            var contraband = nativeObject.Cast<Game::data.Contraband>();
                            if (contraband != null && !string.IsNullOrWhiteSpace(contraband.loc))
                                location = contraband.loc;
                        }
                        catch (Exception)
                        {
                            // The native map key remains a useful location
                            // fallback for other value types.
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(location))
                    locations.Add(location);
                if (!string.IsNullOrWhiteSpace(key) &&
                    !string.Equals(key, location, StringComparison.Ordinal))
                    locations.Add(key);
            }
            return locations;
        }

        private static bool LocationMatchesSide(string location, string side)
        {
            if (string.IsNullOrWhiteSpace(location))
                return false;
            // BodyLib uses short native location IDs for the back legs;
            // their corresponding images are ContrabandBackLegL/R.
            if (string.Equals(location.Trim(), "legl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(location.Trim(), "legr", StringComparison.OrdinalIgnoreCase))
                return string.Equals(side, "back", StringComparison.OrdinalIgnoreCase);
            if (string.Equals(side, "back", StringComparison.OrdinalIgnoreCase))
                return location.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    location.IndexOf("front", StringComparison.OrdinalIgnoreCase) < 0;
            if (string.Equals(side, "front", StringComparison.OrdinalIgnoreCase))
                return location.IndexOf("front", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    location.IndexOf("back", StringComparison.OrdinalIgnoreCase) < 0;
            return false;
        }

        private static Game::play.day.booth.Paper FindPhoto(
            Game::play.day.booth.Booth booth)
        {
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (string.Equals(paper.def?.id, "Photo", StringComparison.OrdinalIgnoreCase))
                        return paper;
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return null;
        }

        private static bool IsCounterReady(Game::play.day.booth.Paper paper)
        {
            var item = paper?.deskItem;
            return item != null && item.visible &&
                item.state == Game::data.DeskItemState.NORMAL;
        }

        private static Game::play.day.Traveler GetTraveler(
            Game::play.day.booth.Booth booth)
        {
            return booth?.engine?.env?.traveler ?? booth?.travelerEnt?.traveler;
        }

        private static IntPtr GetTravelerPointer(Game::play.day.booth.Booth booth)
        {
            return GetTraveler(booth)?.Pointer ?? IntPtr.Zero;
        }

        public static void Suspend()
        {
            Unregister();
        }

        private static void Unregister()
        {
            if (registeredAction != null && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredAction);

            registeredAction = null;
            registeredPaperPointer = IntPtr.Zero;
            registeredDayId = -1;
            registeredTravelerPointer = IntPtr.Zero;
        }
    }
}
