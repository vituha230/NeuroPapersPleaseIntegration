using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using NeuroSdk;


namespace PapersPleaseIntegration;

[BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
public class Plugin : BasePlugin
{
    internal static new ManualLogSource Log;

    // Development-only fast automatic startup. Set to false for normal pacing.
    public static bool debug_mode = true;

    // Debug day selection on the load screen. Set to 0 to use the latest save.
    public static int debug_start_day = 18;

    // Debug-only: invoke the native day-16 runner attack from Start day.
    public static bool debug_trigger_day16_attack = false;

    // Show a native-validity debug overlay in the top-left corner.
    public static bool debug_show_traveller_valid = true;

    // Inspection mode: send context without automatic button input.
    // Set to false to restore the automatic game-start sequence.
    public static bool no_inputs = false;

    // Development flag: skip automatic bulletin page inspection and expose
    // Start day as soon as the bulletin and megaphone are available.
    public static bool no_bulletin_check = false;

    // Development toggle for the match_discrepancy action schema.
    // False keeps the plain-string schema; true exposes the filtered catalog as enums.
    public static bool debug_match_discrepancy_enum_schema = false;

    public override void Load()
    {
        // Plugin startup logic
        Log = base.Log;
        // Debug flags are intentionally code-controlled, not config-overridable.
        no_bulletin_check = false;
        Log.LogInfo($"Plugin {MyPluginInfo.PLUGIN_GUID} is loaded!");

        Harmony.CreateAndPatchAll(typeof(Patches.ConnectionGreetingPatch));
        NeuroSdkSetup.Initialize("PapersPlease");
        AddComponent<Patches.TravellerValidityOverlay>();
        var travellerHarmony = Harmony.CreateAndPatchAll(typeof(Patches.TravellerValidityOverlay));
        Patches.TravellerValidityOverlay.PatchConsoleCounter(travellerHarmony);
        Harmony.CreateAndPatchAll(typeof(Patches.AutoStartPatch));
        Harmony.CreateAndPatchAll(typeof(Patches.DayStartSequencePatch));
        Harmony.CreateAndPatchAll(typeof(Patches.StartDayActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.PokeManager));
        Harmony.CreateAndPatchAll(typeof(Patches.GameplayTracePatch));
        Harmony.CreateAndPatchAll(typeof(Patches.RifleTracePatch));
        Harmony.CreateAndPatchAll(typeof(Patches.DocumentActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.ClockActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.SpeechContextPatch));
        Harmony.CreateAndPatchAll(typeof(Patches.SpeechLogActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.CitationContextPatch));
        Harmony.CreateAndPatchAll(typeof(Patches.EventContextPatch));
        Harmony.CreateAndPatchAll(typeof(Patches.TerroristAttackActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.DayEndMenuManager));
        Harmony.CreateAndPatchAll(typeof(Patches.InspectionModeManager));
        Harmony.CreateAndPatchAll(typeof(Patches.InspectableActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.InspectionBootstrapPatch));
        Harmony.CreateAndPatchAll(typeof(Patches.InspectionGameInputPatch));
        Harmony.CreateAndPatchAll(typeof(Patches.InspectionNoRoutePatch));
        Harmony.CreateAndPatchAll(typeof(Patches.RulebookActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.RulebookForceManager));
        Harmony.CreateAndPatchAll(typeof(Patches.StampActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.DetainActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.FingerprintActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.SearchActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.PhotoActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.EzicAgentActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.EzicDecoderActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.EzicActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.EzicCodeKeyActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.InvestigatorActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.BusinessCardActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.PlaqueActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.TimeBombActionManager));
        Harmony.CreateAndPatchAll(typeof(Patches.GiveBackActionManager));

    }
}
