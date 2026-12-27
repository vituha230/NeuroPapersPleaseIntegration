extern alias Game;

using System;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;

namespace PapersPleaseIntegration.Patches
{
    // Read-only diagnostics for the native day-16 rifle/key interaction.
    // This patch never invokes a gameplay callback; it only records the
    // native state and geometry produced by manual play.
    internal static class RifleTracePatch
    {
        [HarmonyPatch(typeof(Game::play.day.border.RifleButton), "react")]
        [HarmonyPostfix]
        private static void TraceRifleReact(Game::play.day.border.RifleButton __instance)
        {
            LogRifle(__instance, "react");
        }

        [HarmonyPatch(typeof(Game::play.day.border.RifleButton), "set_state", new Type[] { typeof(Game::play.day.border.State) })]
        [HarmonyPostfix]
        private static void TraceRifleState(Game::play.day.border.RifleButton __instance,
            Game::play.day.border.State __0)
        {
            LogRifle(__instance, "set_state", __0);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "rifleButton_onClick")]
        [HarmonyPrefix]
        private static void TraceRifleClick(Game::play.day.border.Border __instance,
            Game::play.day.border.RifleButton __0)
        {
            Plugin.Log.LogInfo(
                $"RIFLE TRACE click: day={__instance?.day?.id}; isTranq={__0?.isTranq}; " +
                $"state={StateTag(__0?.get_state())}; selected={__0?.selected}; " +
                $"snipingEnabled={__instance?.snipingEnabled}; " +
                $"runningPerson={__instance?.runningPerson?.id}; " +
                $"runningPos={Point(__instance?.runningPerson?.pos)}; runningCenter={PersonCenter(__instance?.runningPerson)}.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "snipe")]
        [HarmonyPrefix]
        private static void TraceSnipe(Game::play.day.border.Border __instance,
            Game::app.vis.PointData __0)
        {
            var selected = __instance?.getSelectedRifleButton();
            Plugin.Log.LogInfo(
                $"RIFLE TRACE snipe: day={__instance?.day?.id}; pos={Point(__0)}; " +
                $"selectedTranq={selected?.isTranq}; selectedState={StateTag(selected?.get_state())}; " +
                $"bullets={selected?.numBullets}; runningPerson={__instance?.runningPerson?.id}; " +
                $"runningPos={Point(__instance?.runningPerson?.pos)}; runningCenter={PersonCenter(__instance?.runningPerson)}; " +
                $"enemies={__instance?.enemies?.length}.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "checkSniped")]
        [HarmonyPostfix]
        private static void TraceCheckSniped(Game::play.day.border.Border __instance,
            Game::play.day.border.Person __0, Game::app.vis.PointData __1,
            string __2, bool __result)
        {
            Plugin.Log.LogInfo(
                $"RIFLE TRACE checkSniped: day={__instance?.day?.id}; " +
                $"person={__0?.id}; pos={Point(__1)}; anim={__2}; result={__result}; " +
                $"personPos={Point(__0?.pos)}; personCenter={PersonCenter(__0)}.");
        }

        [HarmonyPatch(typeof(Game::play.day.booth.KeyDesk), "prepareForOpen")]
        [HarmonyPostfix]
        private static void TraceKeyDeskPrepare(Game::play.day.booth.KeyDesk __instance,
            Game::Array __0)
        {
            Plugin.Log.LogInfo(
                $"KEY TRACE prepare: day={__instance?.border?.day?.id}; open={__instance?.get_open()}; " +
                $"items={__0?.length}; draggers={__instance?.keyDraggers?.length}; " +
                $"pos={Point(__instance?.worldPos())}; rect={Rect(__instance?.worldRect())}.");
            if (__0 == null)
                return;
            for (int i = 0; i < __0.length && i < 20; i++)
            {
                try
                {
                    var item = ((Il2CppObjectBase)__0.__get(i)).Cast<Game::play.day.booth.DeskItem>();
                    Plugin.Log.LogInfo(
                        $"KEY TRACE item {i}: id={item?.id}; idWithIndex={item?.idWithIndex}; " +
                        $"placement={item?.placement}; visible={item?.visible}; " +
                        $"pos={Point(item?.worldPos())}; center={Point(item?.autoUnclippedCenter())}.");
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogInfo($"KEY TRACE item {i} error: {ex.Message}");
                }
            }
            DumpDraggers(__instance);
        }

        private static void DumpDraggers(Game::play.day.booth.KeyDesk desk)
        {
            var draggers = desk?.keyDraggers;
            if (draggers == null)
                return;
            for (int i = 0; i < draggers.length && i < 20; i++)
            {
                try
                {
                    var dragger = ((Il2CppObjectBase)draggers.__get(i)).Cast<Game::play.day.booth.KeyDragger>();
                    Plugin.Log.LogInfo(
                        $"KEY TRACE dragger {i}: item={dragger?.keyDeskItem?.idWithIndex}; " +
                        $"isKey={dragger?.isKey}; start={Point(dragger?.startPos)}; " +
                        $"end={Point(dragger?.interpEndPos)}; draggedWhileOpening={dragger?.draggedWhileOpening}.");
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogInfo($"KEY TRACE dragger {i} error: {ex.Message}");
                }
            }
        }

        private static void LogRifle(Game::play.day.border.RifleButton rifle, string callback,
            Game::play.day.border.State state = null)
        {
            Plugin.Log.LogInfo(
                $"RIFLE TRACE {callback}: isTranq={rifle?.isTranq}; state={StateTag(state ?? rifle?.get_state())}; " +
                $"selected={rifle?.selected}; bullets={rifle?.numBullets}; " +
                $"key={rifle?.keyDeskItemId}; draggingKey={rifle?.draggingKeyDeskItem?.idWithIndex}; " +
                $"pos={Point(rifle?.worldPos())}; rect={Rect(rifle?.worldRect())}; " +
                $"rect={Rect(rifle?.worldRect())}.");
        }

        private static string StateTag(Game::play.day.border.State state)
        {
            try
            {
                return state?.getTag() ?? "null";
            }
            catch (Exception ex)
            {
                return "error:" + ex.Message;
            }
        }

        private static string PersonCenter(Game::play.day.border.Person person)
        {
            return person == null ? "null" : $"{person.get_centerX()},{person.get_centerY()}";
        }

        private static string Point(Game::app.vis.PointData point)
        {
            return point == null ? "null" : $"{point.x},{point.y}";
        }

        private static string Rect(Game::app.vis.Rect rect)
        {
            return rect == null ? "null" : $"{rect.x},{rect.y},{rect.w},{rect.h}";
        }
    }
}
