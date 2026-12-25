extern alias Game;

using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;

namespace PapersPleaseIntegration.Patches
{
    internal class StampTracePatch
    {
        private static int ticks;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TraceStampBar(Game::play.day.booth.Booth __instance)
        {
            if (++ticks % 120 != 0 || __instance.stampBar == null)
                return;

            Plugin.Log.LogInfo($"STAMP TRACE: bar={__instance.stampBar.GetType().FullName}; open={__instance.stampBar.get_open()}; animating={__instance.stampBar.autoIsAnimating()}; soloItem={__instance.stampBar.get_stampingSoloDeskItem()?.id}");
            try
            {
                DumpCommon(__instance);
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogInfo($"STAMP COMMON ERROR: {ex.Message}");
            }

            try
            {
                var bar = ((Il2CppObjectBase)__instance.stampBar).Cast<Game::play.day.booth.StampBar>();
                DumpStampBar(bar);
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogInfo($"STAMP BAR CAST: {ex.Message}");
            }

            try
            {
                var desk = ((Il2CppObjectBase)__instance.stampBar).Cast<Game::play.day.booth.StampDesk>();
                DumpStampDesk(desk);
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogInfo($"STAMP DESK CAST: {ex.Message}");
            }
        }

        private static void DumpCommon(Game::play.day.booth.Booth booth)
        {
            var bar = booth.stampBar;
            var approvedRect = bar.autoGetOpenStampRect(Game::data.StampApprovalKind.APPROVED);
            var deniedRect = bar.autoGetOpenStampRect(Game::data.StampApprovalKind.DENIED);
            var approvedClick = bar.autoStampClickWorldPos(Game::data.StampApprovalKind.APPROVED);
            var deniedClick = bar.autoStampClickWorldPos(Game::data.StampApprovalKind.DENIED);
            Plugin.Log.LogInfo($"STAMP COMMON: approvedRect={Rect(approvedRect)}; deniedRect={Rect(deniedRect)}; approvedClick={Point(approvedClick)}; deniedClick={Point(deniedClick)}");
        }

        private static void DumpStampBar(Game::play.day.booth.StampBar bar)
        {
            Plugin.Log.LogInfo($"STAMP BAR: open={bar.get_open()}; enabled={bar.enabled}; pos={Point(bar.pos)}; world={Point(bar.worldPos())}; rect={Rect(bar.worldRect())}; toggle={Point(bar.autoToggleClickWorldPos())}");
            DumpPieces(bar.approveDenyBarPieces, "approveDeny");
            DumpPieces(bar.reasonBarPieces, "reason");
            DumpStamp(bar.approveStamp, "approve");
            DumpStamp(bar.denyStamp, "deny");
            DumpStamp(bar.reasonStamp, "reason");
            var layout = bar.trunk?.trunkEnv?.layout;
            Plugin.Log.LogInfo($"STAMP BAR LAYOUT: stampDesk={Rect(layout?.stampDesk)}");
        }

        private static void DumpStampDesk(Game::play.day.booth.StampDesk desk)
        {
            Plugin.Log.LogInfo($"STAMP DESK: open={desk.get_open()}; enabled={desk.enabled}; pos={Point(desk.pos)}; world={Point(desk.worldPos())}; rect={Rect(desk.worldRect())}; pullRing={Point(desk.tutorGetPullChainRingCenterInWorld())}; approvedClick={Point(desk.tutorGetApprovedStampClickWorldPos())}");
            DumpPieces(desk.approveBarPieces, "approveBar");
            DumpPieces(desk.denyBarPieces, "denyBar");
            DumpPieces(desk.reasonBarPieces, "reasonBar");
            DumpStamp(desk.approveStamp, "approve");
            DumpStamp(desk.denyStamp, "deny");
            DumpStamp(desk.reasonStamp, "reason");
            var layout = desk.trunk?.trunkEnv?.layout;
            Plugin.Log.LogInfo($"STAMP DESK LAYOUT: stampDesk={Rect(layout?.stampDesk)}");
        }

        private static void DumpPieces(Game::play.day.booth.BarPiecesEnt pieces, string label)
        {
            if (pieces == null)
                return;
            Plugin.Log.LogInfo($"STAMP PIECES {label}: visible={pieces.visible}; pos={Point(pieces.pos)}; world={Point(pieces.worldPos())}; rect={Rect(pieces.worldRect())}; hit={Rect(pieces._hitTestWorldRect)}; stamps={pieces.stamps?.length}");
            if (pieces.stamps == null)
                return;
            for (int i = 0; i < pieces.stamps.length; i++)
            {
                var stamp = ((Il2CppObjectBase)pieces.stamps[i]).Cast<Game::play.day.booth.Stamp>();
                DumpStamp(stamp, $"{label}[{i}]");
            }
        }

        private static void DumpStamp(Game::play.day.booth.Stamp stamp, string label)
        {
            if (stamp == null)
                return;
            Plugin.Log.LogInfo($"STAMP {label}: type={stamp.approvalType}; visible={stamp.visible}; stamping={stamp.get_stamping()}; pos={Point(stamp.pos)}; world={Point(stamp.worldPos())}; rect={Rect(stamp.worldRect())}; click={Point(stamp.autoClickWorldPos())}; work={Point(stamp._workPoint)}; clipParent={Rect(stamp.clipInParent)}; clipLocal={Rect(stamp.clipInLocal)}; top={Point(stamp.topSprite?.pos)}; bot={Point(stamp.botSprite?.pos)}");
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
