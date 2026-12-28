extern alias Game;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Messages.Outgoing;
using NeuroSdk.Websocket;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class DayEndExpenseAction : NeuroAction
    {
        private readonly Game::play.night.ent.BudgetLineEnt line;
        private readonly string name;

        public DayEndExpenseAction(Game::play.night.ent.BudgetLineEnt line,
            string actionName)
        {
            this.line = line;
            name = actionName;
        }

        public override string Name => ActionNames.Normalize(name);
        protected override string Description =>
            $"{name}: {DayEndMenuManager.ExpenseCostText(line)} to maintain.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return DayEndMenuManager.ValidateToggle(line);
        }

        protected override void Execute()
        {
            DayEndMenuManager.Toggle(line);
        }
    }

    internal sealed class DayEndSleepAction : NeuroAction
    {
        public override string Name => ActionNames.Normalize("SLEEP (end the day)");
        protected override string Description => "End the day and continue to the next day.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return DayEndMenuManager.CanSleep()
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("The native sleep button is no longer available.");
        }

        protected override void Execute()
        {
            DayEndMenuManager.Sleep();
        }
    }

    internal static class DayEndMenuManager
    {
        private const string ForceMessage = "Manage your expenses";

        private static ActionWindow currentWindow;
        private static GameObject windowHost;
        private static Game::play.night.ent.BudgetEnt activeBudget;
        private static int activeDayId = -1;
        private static bool sessionActive;
        private static bool contextSent;
        private static bool forceActive;
        private static bool forceScheduled;
        private static bool actionBusy;
        private static bool sleepRequested;
        private static IntPtr sleepBudgetPointer;
        private static int sleepDayId = -1;
        private static int generation;
        private static string lastExpenseSignature;

        [HarmonyPatch(typeof(Game::play.night.ent.BudgetEnt), "update")]
        [HarmonyPostfix]
        private static void TrackBudget(Game::play.night.ent.BudgetEnt __instance)
        {
            if (__instance?.day == null)
                return;

            // Do not recreate the force while the native sleep transition is
            // running. A new budget/day object is allowed to reset that state.
            bool sameSleepTransition = sleepRequested &&
                __instance.Pointer == sleepBudgetPointer && __instance.day.id == sleepDayId;
            if (sameSleepTransition)
                return;
            if (sleepRequested)
                sleepRequested = false;

            if (activeBudget != null && activeBudget.Pointer != __instance.Pointer)
                EndSession();
            if (activeDayId != __instance.day.id)
                EndSession();

            activeBudget = __instance;
            activeDayId = __instance.day.id;

            // The native day-end screen disables checkpoint controls as soon
            // as it appears. Suspend normal actions then, not only when the
            // optional expense force is eventually created.
            ActionSuspension.SetDayEndSuspended(true);

            if (!IsReady(__instance))
                return;

            sessionActive = true;
            if (!contextSent)
            {
                contextSent = true;
                string context = BuildContext(__instance);
                Plugin.Log.LogInfo("Day-end screen context:\n" + context);
                NeuroContext.Support(context);
                ScheduleForce();
                return;
            }

            string signature = ExpenseSignature(__instance);
            if (signature != lastExpenseSignature)
            {
                lastExpenseSignature = signature;
                if (forceActive && !actionBusy && !forceScheduled)
                    ScheduleForce();
            }
            if (!forceActive && !actionBusy && !forceScheduled)
                ScheduleForce();
        }

        [HarmonyPatch(typeof(Game::play.screen.NightScreen), "update")]
        [HarmonyPostfix]
        private static void TrackNightScreen(Game::play.screen.NightScreen __instance)
        {
            if (__instance?.budgetEnt == null || activeBudget == null ||
                __instance.budgetEnt.Pointer != activeBudget.Pointer ||
                !__instance.haveClickedSleep)
                return;
            RequestSleepEnd(activeBudget);
        }

        [HarmonyPatch(typeof(Game::play.screen.NightScreen), "onClickSleep")]
        [HarmonyPrefix]
        private static void TrackSleepClick(Game::play.screen.NightScreen __instance)
        {
            if (__instance?.budgetEnt == null || activeBudget == null ||
                __instance.budgetEnt.Pointer != activeBudget.Pointer || sleepRequested)
                return;
            RequestSleepEnd(activeBudget);
        }

        private static bool IsReady(Game::play.night.ent.BudgetEnt budget)
        {
            try
            {
                return budget?.family != null && budget.dayTextField != null &&
                    !string.IsNullOrWhiteSpace(budget.dayTextField.text) &&
                    budget.sleepButton != null && budget.sleepButton.buttonVisible &&
                    budget.budgetLineEnts != null && budget.budgetLineEnts.length > 0 &&
                    !budget.autoIsAnimating();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void ScheduleForce()
        {
            if (forceScheduled || !sessionActive || actionBusy || sleepRequested ||
                activeBudget == null || WebsocketConnection.Instance == null)
                return;

            forceScheduled = true;
            int currentGeneration = ++generation;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(ForceAfterDelay(currentGeneration));
        }

        private static IEnumerator ForceAfterDelay(int currentGeneration)
        {
            // Let the normal context message leave the queue before the force.
            yield return new WaitForSecondsRealtime(0.2f);
            forceScheduled = false;
            if (currentGeneration != generation || !sessionActive || actionBusy ||
                sleepRequested || !IsReady(activeBudget))
                yield break;
            CreateForce();
        }

        private static void CreateForce()
        {
            if (!sessionActive || forceActive || actionBusy || sleepRequested ||
                activeBudget == null)
                return;
            if (currentWindow != null &&
                currentWindow.CurrentState != ActionWindow.State.Ended)
                return;

            try
            {
                if (windowHost == null)
                {
                    windowHost = new GameObject("DayEndForceHost")
                    {
                        hideFlags = HideFlags.HideAndDontSave
                    };
                }

                currentWindow = ActionWindow.Create(windowHost);
                var actionNames = new HashSet<string> { ActionNames.Normalize("SLEEP (end the day)") };
                foreach (var line in GetToggleLines(activeBudget))
                {
                    string baseName = ExpenseActionName(line);
                    string actionName = baseName;
                    int suffix = 2;
                    while (!actionNames.Add(ActionNames.Normalize(actionName)))
                        actionName = $"{baseName} ({suffix++})";
                    currentWindow.AddAction(new DayEndExpenseAction(line, actionName));
                }
                currentWindow.AddAction(new DayEndSleepAction());
                currentWindow.SetForce(() => false, ForceMessage,
                    BuildExpenseState(activeBudget), true, ActionsForce.Priority.High);
                currentWindow.Register();
                currentWindow.Force();
                forceActive = true;
                lastExpenseSignature = ExpenseSignature(activeBudget);
                Plugin.Log.LogInfo($"Day-end force sent: {ForceMessage}; " +
                    $"expenses={GetToggleLines(activeBudget).Count}; day={activeDayId}.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not create day-end force: {ex}");
                currentWindow = null;
                forceActive = false;
                ActionSuspension.SetDayEndSuspended(false);
            }
        }

        internal static string ExpenseActionName(Game::play.night.ent.BudgetLineEnt line)
        {
            string lineName = FriendlyLineName(line);
            return (line.get_enabled() ? "Deselect " : "Select ") + lineName;
        }

        internal static bool CanToggle(Game::play.night.ent.BudgetLineEnt line)
        {
            return sessionActive && forceActive && !actionBusy && !sleepRequested &&
                activeBudget != null && line != null && IsToggleable(line) &&
                ContainsLine(activeBudget, line);
        }

        internal static ExecutionResult ValidateToggle(
            Game::play.night.ent.BudgetLineEnt line)
        {
            if (!CanToggle(line))
                return ExecutionResult.Failure("This expense choice is no longer available.");

            // A disabled optional line is still a valid force action. The
            // native screen may have auto-deselected it because it is
            // unaffordable, so report that instead of pretending the select
            // succeeded. Deselecting an expense never needs more credits.
            if (!line.get_enabled() && !HasCreditsFor(activeBudget, line))
                return ExecutionResult.Failure(
                    "Not enough credits for " + FriendlyLineName(line));

            return ExecutionResult.Success("Processing...");
        }

        private static bool HasCreditsFor(Game::play.night.ent.BudgetEnt budget,
            Game::play.night.ent.BudgetLineEnt line)
        {
            var model = budget?.family?.budget;
            if (model == null || line?.budgetLine == null)
                return true;

            try
            {
                // Budget.get_total() is the game's own current available
                // balance. It already includes salary, savings, and the
                // enabled selectable lines, so do not reconstruct that total
                // from the individual lines here. willPay() is not an
                // affordability gate for a deselected line: food can report
                // false even when the native total covers its cost.
                int available = model.get_total();
                int nativeCost = line.budgetLine.cost;
                bool enoughByTotal = nativeCost >= 0 || available >= -nativeCost;
                Plugin.Log.LogInfo(
                    $"Day-end affordability: {FriendlyLineName(line)}; available={available}; " +
                    $"nativeCost={nativeCost}; enoughByTotal={enoughByTotal}.");
                return enoughByTotal;
            }
            catch (Exception ex)
            {
                // Do not block a valid action merely because an optional
                // native budget adaptor is unavailable.
                Plugin.Log.LogWarning(
                    $"Could not check day-end affordability for {FriendlyLineName(line)}: {ex}");
                return true;
            }
        }

        internal static void Toggle(Game::play.night.ent.BudgetLineEnt line)
        {
            if (!CanToggle(line))
                return;

            actionBusy = true;
            forceActive = false;
            var budget = activeBudget;
            bool oldEnabled = line.get_enabled();
            try
            {
                ClickBudgetLine(budget, line);
                if (line.get_enabled() == oldEnabled)
                {
                    // Some native line layouts do not deliver a synthetic
                    // pointer click. Preserve the native state update as a
                    // fallback rather than leaving the force stuck.
                    line.set_enabled(!oldEnabled);
                    budget.updateBudgetTotal();
                    Plugin.Log.LogWarning($"Day-end line click did not change state; used native setter for {line.budgetLine?.name}.");
                }
                Plugin.Log.LogInfo($"Day-end expense toggled: {line.budgetLine?.name}; " +
                    $"enabled={line.get_enabled()}.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Day-end expense toggle failed: {ex}");
            }
            finally
            {
                actionBusy = false;
                if (!sleepRequested && activeBudget != null)
                {
                    lastExpenseSignature = ExpenseSignature(activeBudget);
                    ScheduleForce();
                }
            }
        }

        internal static bool CanSleep()
        {
            if (!sessionActive || !forceActive || actionBusy || sleepRequested ||
                activeBudget?.sleepButton == null)
                return false;
            try
            {
                return activeBudget.sleepButton.buttonVisible && activeBudget.sleepButton.get_enabled();
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void Sleep()
        {
            if (!CanSleep())
                return;

            var budget = activeBudget;
            var button = budget.sleepButton;
            RequestSleepEnd(budget);
            Plugin.Log.LogInfo("Day-end SLEEP action: invoking the native sleep button.");
            try
            {
                budget.sleepButton_onClick(button);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Day-end sleep action failed: {ex}");
                sleepRequested = false;
                ActionSuspension.SetDayEndSuspended(false);
                if (activeBudget == null)
                {
                    activeBudget = budget;
                    activeDayId = budget.day?.id ?? -1;
                    sessionActive = true;
                    ScheduleForce();
                }
            }
        }

        private static void RequestSleepEnd(Game::play.night.ent.BudgetEnt budget)
        {
            if (budget == null || sleepRequested)
                return;
            sleepRequested = true;
            sleepBudgetPointer = budget.Pointer;
            sleepDayId = budget.day?.id ?? -1;
            EndSession();
            Plugin.Log.LogInfo("Day-end session ended; native sleep transition owns the screen.");
        }

        private static void EndSession()
        {
            generation++;
            EndCurrentWindow();
            sessionActive = false;
            contextSent = false;
            forceActive = false;
            forceScheduled = false;
            actionBusy = false;
            activeBudget = null;
            activeDayId = -1;
            lastExpenseSignature = null;
            if (!sleepRequested)
                ActionSuspension.SetDayEndSuspended(false);
        }

        private static void EndCurrentWindow()
        {
            if (currentWindow != null &&
                currentWindow.CurrentState != ActionWindow.State.Ended)
                currentWindow.End();
            currentWindow = null;
        }

        private static List<Game::play.night.ent.BudgetLineEnt> GetToggleLines(
            Game::play.night.ent.BudgetEnt budget)
        {
            var result = new List<Game::play.night.ent.BudgetLineEnt>();
            if (budget?.budgetLineEnts == null)
                return result;

            for (int i = 0; i < budget.budgetLineEnts.length; i++)
            {
                if (!TryCast<Game::play.night.ent.BudgetLineEnt>(
                    budget.budgetLineEnts.__get(i), out var line) || line == null)
                    continue;
                if (IsToggleable(line))
                    result.Add(line);
            }
            return result;
        }

        private static bool ContainsLine(Game::play.night.ent.BudgetEnt budget,
            Game::play.night.ent.BudgetLineEnt expected)
        {
            if (budget?.budgetLineEnts == null || expected == null)
                return false;
            for (int i = 0; i < budget.budgetLineEnts.length; i++)
            {
                if (TryCast<Game::play.night.ent.BudgetLineEnt>(budget.budgetLineEnts.__get(i),
                    out var line) && line != null && line.Pointer == expected.Pointer)
                    return true;
            }
            return false;
        }

        private static bool IsToggleable(Game::play.night.ent.BudgetLineEnt line)
        {
            if (line?.budgetLine == null)
                return false;
            // Ezic Gift is a required story bonus, not a player-selectable
            // expense. Keep it in the summary, but never add a toggle action.
            if (IsEzicGift(line))
                return false;
            try
            {
                if (IsInformationLine(line.budgetLine) ||
                    SameNative(line.budgetLine.kind, Game::play.night.LineKind.RENT) ||
                    IsRequired(line.budgetLine))
                    return false;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsInformationLine(Game::play.night.Line line)
        {
            return SameNative(line.kind, Game::play.night.LineKind.SAVINGS) ||
                SameNative(line.kind, Game::play.night.LineKind.SALARY) ||
                SameNative(line.kind, Game::play.night.LineKind.PENALTIES) ||
                SameNative(line.kind, Game::play.night.LineKind.BRIBES);
        }

        private static bool IsRequired(Game::play.night.Line line)
        {
            return line?.mustPay != null &&
                SameNative(line.mustPay, Game::play.night.MustPay.YES);
        }

        private static bool IsEzicGift(Game::play.night.ent.BudgetLineEnt line)
        {
            string name = line?.budgetLine?.name;
            if (string.IsNullOrWhiteSpace(name))
                return false;

            string normalized = name.Replace(" ", "").Replace("_", "").Replace("-", "");
            return string.Equals(normalized, "EZICGIFT", StringComparison.OrdinalIgnoreCase);
        }

        private static string FriendlyLineName(Game::play.night.ent.BudgetLineEnt line)
        {
            string name = line?.budgetLine?.name;
            if (string.IsNullOrWhiteSpace(name))
                return "expense";
            switch (name.ToLowerInvariant())
            {
                case "food": return "food";
                case "heat": return "heat";
                case "rent": return "rent";
                default: return name;
            }
        }

        private static string BuildContext(Game::play.night.ent.BudgetEnt budget)
        {
            var parts = new List<string>();
            AddPart(parts, FormatDayTitle(budget.dayTextField?.text));

            AddMessages(parts, budget);

            AddFamily(parts, budget);
            AddBudgetLines(parts, budget);
            AddPart(parts, budget.budgetTotalTextField?.text);
            return string.Join("\n", parts);
        }

        private static void AddMessages(List<string> parts,
            Game::play.night.ent.BudgetEnt budget)
        {
            // Native createMessageTexts renders Family.messages as
            // RevealTextEnt objects. Prefer the rendered text, but use the
            // native message list if the visual entries have not been created
            // yet so the context never loses the day-end summary.
            int visualCount = budget.messageTextFields?.length ?? 0;
            int nativeCount = budget.family?.messages?.length ?? 0;
            int count = Math.Max(visualCount, nativeCount);
            for (int i = 0; i < count; i++)
            {
                string text = null;
                if (i < visualCount)
                    text = ReadText(budget.messageTextFields.__get(i));
                if (string.IsNullOrWhiteSpace(text) && i < nativeCount)
                    text = ReadText(budget.family.messages.__get(i));
                AddPart(parts, text);
            }
        }

        private static void AddFamily(List<string> parts,
            Game::play.night.ent.BudgetEnt budget)
        {
            var family = budget.family;
            if (family == null)
                return;

            var statuses = new List<string>();
            if (family.members != null)
            {
                for (int i = 0; i < family.members.length; i++)
                {
                    if (!TryCast<Game::play.night.FamilyMember>(family.members.__get(i),
                        out var member) || member == null)
                        continue;
                    string description = null;
                    try
                    {
                        description = member.getDescription();
                    }
                    catch (Exception)
                    {
                    }
                    string displayName = GetFamilyMemberDisplayName(member);
                    if (string.IsNullOrWhiteSpace(description))
                        description = displayName;
                    else
                    {
                        // getDescription() starts with an internal id such as
                        // "wife" or "mil". Replace that prefix with the native
                        // localized name while preserving the status text.
                        int colon = description.IndexOf(':');
                        string prefix = colon >= 0
                            ? description.Substring(0, colon).Trim()
                            : description.Trim();
                        bool internalPrefix =
                            string.Equals(prefix, member.id, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(prefix, member.budgetName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(prefix, "mil", StringComparison.OrdinalIgnoreCase);
                        if (internalPrefix && colon >= 0)
                            description = displayName + description.Substring(colon);
                        else if (internalPrefix)
                            description = displayName;
                    }
                    description = FormatMemberStatus(description);
                    if (!string.IsNullOrWhiteSpace(description))
                        statuses.Add(description);
                }
            }
            if (statuses.Count > 0)
            {
                bool allSame = statuses.TrueForAll(x => x == statuses[0]);
                AddPart(parts, "Family status: " +
                    (allSame && statuses.Count > 1
                        ? "all are " + statuses[0]
                        : string.Join(", ", statuses)));
            }

            string apartmentClass = family.apartmentClass?.get();
            if (!string.IsNullOrWhiteSpace(apartmentClass))
                AddPart(parts, "Apartment class: " + apartmentClass);

            // haveFamilyPassports is the adaptor backed by the actual passport
            // inventory. numFamilyPassports is a separate counter and is zero
            // even when the player can see several passports on the screen.
            int? passportAdaptor = ReadInt(family.haveFamilyPassports);
            int passports = Math.Max(passportAdaptor ?? 0, family.numFamilyPassports);
            string passportText = passportAdaptor.HasValue || family.numFamilyPassports > 0
                ? passports.ToString()
                : "unavailable";
            AddPart(parts, "Passports: " + passportText);

            int? savings = ReadInt(family.savings);
            if (!savings.HasValue)
                savings = FindLineCost(budget, Game::play.night.LineKind.SAVINGS);
            if (savings.HasValue)
                AddPart(parts, $"Current savings: {savings.Value}");

            int? salary = FindLineCost(budget, Game::play.night.LineKind.SALARY);
            if (salary.HasValue)
                AddPart(parts, $"Salary earned today: {salary.Value}");
        }

        private static void AddBudgetLines(List<string> parts,
            Game::play.night.ent.BudgetEnt budget)
        {
            bool added = false;
            if (budget.budgetLineEnts != null)
            {
                for (int i = 0; i < budget.budgetLineEnts.length; i++)
                {
                    if (!TryCast<Game::play.night.ent.BudgetLineEnt>(budget.budgetLineEnts.__get(i),
                        out var lineEnt) || lineEnt?.budgetLine == null)
                        continue;
                    var line = lineEnt.budgetLine;
                    if (IsInformationLine(line) ||
                        SameNative(line.kind, Game::play.night.LineKind.SALARY) ||
                        SameNative(line.kind, Game::play.night.LineKind.SAVINGS))
                        continue;
                    string state = lineEnt.get_enabled() ? "selected" : "deselected";
                    string required = IsRequired(line) ? ", required" : "";
                    AddPart(parts, $"{line.name}: ${Math.Abs(line.cost)} ({state}{required})");
                    added = true;
                }
            }

            // Fallback for a screen whose line ents have not been populated
            // yet; the normal rendered path above is preferred.
            if (!added && budget.family?.budget?.lines != null)
            {
                var lines = budget.family.budget.lines;
                for (int i = 0; i < lines.length; i++)
                {
                    if (!TryCast<Game::play.night.Line>(lines.__get(i), out var line) ||
                        line == null || IsInformationLine(line))
                        continue;
                    AddPart(parts, $"{line.name}: ${Math.Abs(line.cost)} ({(line.enabled ? "selected" : "deselected")}{(IsRequired(line) ? ", required" : "")})");
                }
            }
        }

        internal static string ExpenseCostText(Game::play.night.ent.BudgetLineEnt line)
        {
            int cost = line?.budgetLine?.cost ?? 0;
            return $"${Math.Abs(cost)}";
        }

        private static string BuildExpenseState(Game::play.night.ent.BudgetEnt budget)
        {
            var parts = new List<string>();
            string available = budget.budgetTotalTextField?.text;
            if (string.IsNullOrWhiteSpace(available))
                available = $"${budget.family?.budget?.get_total() ?? 0}";
            parts.Add("Available credits: " + available);

            int? savings = ReadInt(budget.family?.savings);
            if (savings.HasValue)
                parts.Add($"Current savings: {savings.Value}");
            int? salary = FindLineCost(budget, Game::play.night.LineKind.SALARY);
            if (salary.HasValue)
                parts.Add($"Salary earned today: {salary.Value}");

            // Include rent as well as every optional expense so the force is a
            // complete maintenance-cost summary, not just a list of buttons.
            if (budget.budgetLineEnts != null)
            {
                for (int i = 0; i < budget.budgetLineEnts.length; i++)
                {
                    if (!TryCast<Game::play.night.ent.BudgetLineEnt>(budget.budgetLineEnts.__get(i),
                        out var lineEnt) || lineEnt?.budgetLine == null)
                        continue;
                    var line = lineEnt.budgetLine;
                    if (SameNative(line.kind, Game::play.night.LineKind.SAVINGS) ||
                        SameNative(line.kind, Game::play.night.LineKind.SALARY))
                        continue;
                    string state = lineEnt.get_enabled() ? "selected" : "deselected";
                    string required = IsRequired(line) ? ", required" : "";
                    parts.Add($"{FriendlyLineName(lineEnt)}: {ExpenseCostText(lineEnt)} " +
                        $"to maintain ({state}{required})");
                }
            }
            return string.Join("\n", parts);
        }

        private static string FormatDayTitle(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return text;
            string trimmed = text.Trim();
            if (trimmed.StartsWith("End of ", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            if (trimmed.StartsWith("DAY ", StringComparison.OrdinalIgnoreCase))
                return "End of DAY " + trimmed.Substring(4);
            return trimmed;
        }

        private static string GetFamilyMemberDisplayName(
            Game::play.night.FamilyMember member)
        {
            if (member == null)
                return null;

            // Use the native localized fields for every family member.
            // There is no hardcoded display-name fallback.
            if (!string.IsNullOrWhiteSpace(member.statusName))
                return member.statusName;
            if (!string.IsNullOrWhiteSpace(member.messageName))
                return member.messageName;
            return member.id;
        }

        private static string FormatMemberStatus(string description)
        {
            if (string.IsNullOrWhiteSpace(description))
                return description;

            var conditions = new List<string>();
            var matches = Regex.Matches(description,
                @"\(([^()]*?)\s*=\s*(-?\d+)\s*\)");
            foreach (Match match in matches)
            {
                string condition = match.Groups[1].Value.Trim();
                if (!int.TryParse(match.Groups[2].Value, out int value) || value == 0)
                    continue;
                if (condition.Equals("sick", StringComparison.OrdinalIgnoreCase))
                    conditions.Add(value >= 2 ? "very sick" : "sick");
                else
                    conditions.Add(condition.ToLowerInvariant());
            }

            string baseText = Regex.Replace(description,
                @"\s*\([^)]*=\s*-?\d+\s*\)", "");
            baseText = Regex.Replace(baseText, @"\s*:\s*", ": ");
            baseText = Regex.Replace(baseText, @"\s+", " ").Trim();
            if (conditions.Count > 0)
            {
                int colon = baseText.IndexOf(':');
                string baseStatus = colon >= 0 ? baseText.Substring(colon + 1).Trim() : "";
                if (colon >= 0 && string.Equals(baseStatus, "OK", StringComparison.OrdinalIgnoreCase))
                    baseText = baseText.Substring(0, colon + 1) + " " + string.Join(", ", conditions);
                // The native status text already contains conditions such as
                // COLD HUNGRY. Do not append a duplicate parenthetical list.
            }
            return baseText;
        }

        private static string ExpenseSignature(Game::play.night.ent.BudgetEnt budget)
        {
            var parts = new List<string>();
            if (budget?.budgetLineEnts != null)
            {
                for (int i = 0; i < budget.budgetLineEnts.length; i++)
                {
                    if (!TryCast<Game::play.night.ent.BudgetLineEnt>(budget.budgetLineEnts.__get(i),
                        out var line) || line?.budgetLine == null)
                        continue;
                    parts.Add($"{line.budgetLine.name}:{line.budgetLine.cost}:{line.get_enabled()}:{line.budgetLine.mustPay}");
                }
            }
            return string.Join("|", parts);
        }

        private static int? FindLineCost(Game::play.night.ent.BudgetEnt budget,
            Game::play.night.LineKind kind)
        {
            if (budget?.family?.budget?.lines == null)
                return null;
            var lines = budget.family.budget.lines;
            for (int i = 0; i < lines.length; i++)
            {
                if (TryCast<Game::play.night.Line>(lines.__get(i), out var line) &&
                    line != null && SameNative(line.kind, kind))
                    return line.cost;
            }
            return null;
        }

        private static int? ReadInt(Game::data.FactAdaptorInt adaptor)
        {
            try
            {
                return adaptor?.get();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string ReadText(object value)
        {
            if (value is string text)
                return text;
            if (TryCast<Game::play.ui.RevealTextEnt>(value, out var reveal) &&
                reveal != null)
                return reveal.get_text();
            return TryCast<Game::app.vis.Text>(value, out var label)
                ? label?.text
                : value?.ToString();
        }

        private static void AddPart(List<string> parts, string text)
        {
            if (string.IsNullOrWhiteSpace(text) || parts.Contains(text))
                return;
            parts.Add(text);
        }

        private static bool SameNative(object first, object second)
        {
            if (first is Il2CppObjectBase a && second is Il2CppObjectBase b)
                return a.Pointer == b.Pointer;
            return false;
        }

        private static bool TryCast<T>(object value, out T result)
            where T : Il2CppObjectBase
        {
            try
            {
                result = value == null ? null : ((Il2CppObjectBase)value).Cast<T>();
                return result != null;
            }
            catch (Exception)
            {
                result = null;
                return false;
            }
        }

        private static void ClickBudgetLine(Game::play.night.ent.BudgetEnt budget,
            Game::play.night.ent.BudgetLineEnt line)
        {
            var click = new Game::app.vis.PointData(
                line.get_checkCenterX(), line.get_checkCenterY());
            line.convertLocalToWorld(click);
            var rect = line.worldRect();
            if (rect == null)
                throw new InvalidOperationException("Budget line rectangle is unavailable.");
            var input = new Game::app.ent.Input(rect);
            var pointer = input.getMainPointer();
            if (pointer == null)
                throw new InvalidOperationException("Budget line pointer is unavailable.");

            bool oldDown = pointer.down;
            bool oldJustDown = pointer.justDown;
            bool oldJustUp = pointer.justUp;
            var oldWorld = pointer.worldPos;
            var oldPreWorld = pointer.preWorldPos;
            var oldJustDownWorld = pointer.justDownWorldPos;
            var oldCapturing = pointer.capturingEnt;
            try
            {
                pointer.down = true;
                pointer.justDown = true;
                pointer.justUp = false;
                pointer.worldPos = click;
                pointer.preWorldPos = click;
                pointer.justDownWorldPos = click;
                line.react(input);

                pointer.preWorldPos = pointer.worldPos;
                pointer.down = false;
                pointer.justDown = false;
                pointer.justUp = true;
                line.react(input);
            }
            finally
            {
                pointer.down = oldDown;
                pointer.justDown = oldJustDown;
                pointer.justUp = oldJustUp;
                pointer.worldPos = oldWorld;
                pointer.preWorldPos = oldPreWorld;
                pointer.justDownWorldPos = oldJustDownWorld;
                pointer.capturingEnt = oldCapturing;
            }
        }

        private static void EnsureCoroutineHost()
        {
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
        }
    }
}
