extern alias Game;

using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;

namespace PapersPleaseIntegration.Patches
{
    internal class GameplayTracePatch
    {
        private static bool dumped;
        private static int dragUpdates;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TraceBooth(Game::play.day.booth.Booth __instance)
        {
            if (dumped || __instance.introRevealTextEnt?.visible != false ||
                __instance.papers?.length <= 0)
                return;

            var node = __instance.papers?.h;
            bool hasPassport = false;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (paper.def?.id?.IndexOf("passport", System.StringComparison.OrdinalIgnoreCase) >= 0)
                        hasPassport = true;
                }
                catch (System.Exception)
                {
                }
                node = node.next;
            }
            if (!hasPassport)
                return;

            dumped = true;
            Plugin.Log.LogInfo($"GAMEPLAY TRACE: traveler={__instance.travelerEnt != null}; waiting={__instance.waitingForFirstTraveler}; ready={__instance.get_readyForNextTraveler()}");
            DumpPapers(__instance);
            DumpFacts(__instance);
            DumpInspectUi(__instance);
        }

        private static void DumpPapers(Game::play.day.booth.Booth booth)
        {
            var node = booth.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    var item = paper.deskItem;
                    Plugin.Log.LogInfo($"GAMEPLAY PAPER {i}: id={paper.def?.id}; idWithIndex={paper.idWithIndex}; placement={item?.placement}; state={item?.state}; visible={item?.visible}; dragging={item?.dragging}; x={item?.pos?.x}; y={item?.pos?.y}; worldX={item?.worldPos()?.x}; worldY={item?.worldPos()?.y}");
                    var visuals = item?.innerVisuals;
                    if (visuals != null)
                    {
                        for (int j = 0; j < visuals.length; j++)
                        {
                            var visual = ((Il2CppObjectBase)visuals[j]).Cast<Game::app.vis.Visual>();
                            Plugin.Log.LogInfo($"GAMEPLAY VISUAL {i}/{j}: name={visual.name}; visible={visual.visible}; x={visual.pos?.x}; y={visual.pos?.y}");
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    Plugin.Log.LogInfo($"GAMEPLAY PAPER ERROR: {ex.Message}");
                }
                node = node.next;
            }
        }

        private static void DumpFacts(Game::play.day.booth.Booth booth)
        {
            try
            {
                var env = booth.engine?.env;
                var map = env?.facts?.facts;
                if (map?._keys == null || map.vals == null)
                    return;

                for (int i = 0; i < map._keys.Length && i < map.vals.Length; i++)
                {
                    string key = map._keys[i];
                    if (string.IsNullOrEmpty(key) || map.vals[i] == null)
                        continue;
                    var fact = ((Il2CppObjectBase)map.vals[i]).Cast<Game::data.Fact>();
                    Plugin.Log.LogInfo($"GAMEPLAY FACT: path={fact.path}; text={fact.value?.text}; localized={fact.value?.localizedText}; date={fact.value?.date}");
                }
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogInfo($"GAMEPLAY FACT ERROR: {ex.Message}");
            }
        }

        private static void DumpInspectUi(Game::play.day.booth.Booth booth)
        {
            try
            {
                var ui = booth.inspectUi;
                Plugin.Log.LogInfo($"GAMEPLAY INSPECT UI: visible={ui?.visible}; disabled={ui?.disabled}; instructions={ui?.instructionsTextField?.text}; selected={ui?.selectedInspectables?.length}; lense={ui?.carouselInspectLense != null}");
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogInfo($"GAMEPLAY INSPECT UI ERROR: {ex.Message}");
            }
        }

        [HarmonyPatch(typeof(Game::play.day.booth.DeskItem), "startCustomDrag")]
        [HarmonyPrefix]
        private static void StartDrag(Game::play.day.booth.DeskItem __instance, Game::app.vis.PointData __0)
        {
            Plugin.Log.LogInfo(
                $"GAMEPLAY DRAG START: id={__instance.id}; " +
                $"itemPos={Point(__instance.pos)}; itemWorld={Point(__instance.worldPos())}; " +
                $"itemCenter={Point(__instance.autoUnclippedCenter())}; pointer={Point(__0)}; " +
                $"dragStartOffset={Point(__instance.dragStartOffset)}; " +
                $"dragStartStagePos={Point(__instance.dragStartStagePos)}");
        }

        [HarmonyPatch(typeof(Game::play.day.booth.DeskItem), "updateCustomDrag")]
        [HarmonyPostfix]
        private static void UpdateDrag(Game::play.day.booth.DeskItem __instance, double __0)
        {
            if (++dragUpdates % 10 != 0)
                return;
            Plugin.Log.LogInfo(
                $"GAMEPLAY DRAG UPDATE: id={__instance.id}; value={__0}; dragging={__instance.dragging}; " +
                $"itemPos={Point(__instance.pos)}; itemWorld={Point(__instance.worldPos())}; " +
                $"itemCenter={Point(__instance.autoUnclippedCenter())}; " +
                $"dragCurStagePos={Point(__instance.dragCurStagePos)}");
        }

        [HarmonyPatch(typeof(Game::play.day.booth.DeskItem), "endCustomDrag")]
        [HarmonyPostfix]
        private static void EndDrag(Game::play.day.booth.DeskItem __instance)
        {
            Plugin.Log.LogInfo(
                $"GAMEPLAY DRAG END: id={__instance.id}; placement={__instance.placement}; " +
                $"state={__instance.state}; itemPos={Point(__instance.pos)}; " +
                $"itemWorld={Point(__instance.worldPos())}; " +
                $"itemCenter={Point(__instance.autoUnclippedCenter())}; " +
                $"dragCurStagePos={Point(__instance.dragCurStagePos)}");
        }

        private static string Point(Game::app.vis.PointData point)
        {
            return point == null ? "null" : $"{point.x},{point.y}";
        }

        [HarmonyPatch(typeof(Game::play.day.booth.InspectUi), "selectInspectableAt")]
        [HarmonyPrefix]
        private static void SelectAt(Game::app.vis.PointData __0)
        {
            Plugin.Log.LogInfo($"GAMEPLAY SELECT AT: x={__0?.x}; y={__0?.y}");
        }

        [HarmonyPatch(typeof(Game::play.day.booth.InspectUi), "selectInspectable")]
        [HarmonyPostfix]
        private static void SelectInspectable(Game::play.day.booth.InspectUi __instance, Game::play.day.booth.Inspectable __0)
        {
            Plugin.Log.LogInfo($"GAMEPLAY SELECT INSPECTABLE: path={__0?.factPath}; x={__0?.rectInBooth?.x}; y={__0?.rectInBooth?.y}");
            DumpInspectionState(__instance.booth);
        }

        private static void DumpInspectionState(Game::play.day.booth.Booth booth)
        {
            try
            {
                var ui = booth.inspectUi;
                var lense = ui?.carouselInspectLense;
                var open = ui?.autoGetOpenButtonCenter();
                Plugin.Log.LogInfo($"GAMEPLAY INSPECTION STATE: visible={ui?.visible}; overlay={ui?.overlayState}; openX={open?.x}; openY={open?.y}; lenseX={lense?.pos?.x}; lenseY={lense?.pos?.y}; highlightX={lense?.highlightRect?.x}; highlightY={lense?.highlightRect?.y}; highlightW={lense?.highlightRect?.w}; highlightH={lense?.highlightRect?.h}; diagram0={ui?.diagram?.r0?.x},{ui?.diagram?.r0?.y}; diagram1={ui?.diagram?.r1?.x},{ui?.diagram?.r1?.y}");

                var all = booth.getAllVisibleInspectables(null);
                if (all != null)
                {
                    for (int i = 0; i < all.length; i++)
                    {
                        var inspectable = ((Il2CppObjectBase)all[i]).Cast<Game::play.day.booth.Inspectable>();
                        Plugin.Log.LogInfo($"GAMEPLAY VISIBLE INSPECTABLE {i}: path={inspectable.factPath}; selectable={inspectable.selectable}; x={inspectable.rectInBooth?.x}; y={inspectable.rectInBooth?.y}; w={inspectable.rectInBooth?.w}; h={inspectable.rectInBooth?.h}");
                    }
                }

                var selected = ui?.selectedInspectables;
                if (selected != null)
                {
                    for (int i = 0; i < selected.length; i++)
                    {
                        var inspectable = ((Il2CppObjectBase)selected[i]).Cast<Game::play.day.booth.Inspectable>();
                        Plugin.Log.LogInfo($"GAMEPLAY SELECTED INSPECTABLE {i}: path={inspectable.factPath}");
                    }
                }
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogInfo($"GAMEPLAY INSPECTION STATE ERROR: {ex.Message}");
            }
        }

        [HarmonyPatch(typeof(Game::play.day.booth.InspectLense), "reactSelectInspectableAt")]
        [HarmonyPrefix]
        private static void LenseSelectAt(Game::app.vis.PointData __0)
        {
            Plugin.Log.LogInfo($"GAMEPLAY LENSE SELECT AT: x={__0?.x}; y={__0?.y}");
        }
    }
}
