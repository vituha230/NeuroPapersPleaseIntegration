extern alias Game;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Websocket;

namespace PapersPleaseIntegration.Patches
{
    /// <summary>
    /// A native inspectable fact and the text shown for it on a paper page.
    /// </summary>
    internal sealed class InspectableField
    {
        public InspectableField(string path, string value, string pageId, int pageIndex)
        {
            Path = path;
            Value = value;
            PageId = pageId;
            PageIndex = pageIndex;
        }

        public string Path { get; }
        public string Value { get; }
        public string PageId { get; }
        public int PageIndex { get; }
    }

    /// <summary>
    /// A value accepted by match_discrepancy and the native path it resolves
    /// to. Most options use the native path as both values; transcript options
    /// use a player-facing label instead of a synthetic Transcript/SpeechN path.
    /// </summary>
    internal sealed class DiscrepancyOption
    {
        public DiscrepancyOption(string path, string label)
        {
            Path = path;
            Label = label;
        }

        public string Path { get; }
        public string Label { get; }
    }

    /// <summary>
    /// Reads inspectable names from native paper definitions. This does not
    /// require a paper (or the rulebook) to be opened first.
    /// </summary>
    internal static class InspectableCatalog
    {
        private static readonly Dictionary<string, string> FieldAliases =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["expDate"] = "ExpirationDate",
                ["expiration"] = "ExpirationDate",
                ["birthDate"] = "BirthDate",
                ["dateOfBirth"] = "BirthDate",
                ["idNumber"] = "IdNumber",
                ["id"] = "IdNumber",
                ["issuingCity"] = "IssuingCity",
                ["useDate"] = "UseDate",
                ["validOn"] = "UseDate"
            };

        internal const string PassportCountryPath = "Passport/Country";
        private const string PassportCountryTargetPath = "Passport";

        internal static Game::play.day.booth.Paper FindPaper(
            Game::play.day.booth.Booth booth, string id)
        {
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 80; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item)
                        .Cast<Game::play.day.booth.Paper>();
                    if (string.Equals(paper.def?.id, id, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(paper.deskItem?.id, id, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(paper.idWithIndex, id, StringComparison.OrdinalIgnoreCase))
                        return paper;
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return null;
        }

        internal static List<Game::play.day.booth.Paper> GetPapers(
            Game::play.day.booth.Booth booth)
        {
            var papers = new List<Game::play.day.booth.Paper>();
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 80; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item)
                        .Cast<Game::play.day.booth.Paper>();
                    if (paper != null)
                        papers.Add(paper);
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return papers;
        }

        internal static List<InspectableField> GetFields(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            var fields = new List<InspectableField>();
            if (booth?.day == null || paper?.def?.pages == null)
                return fields;

            var env = paper.boothEnv ?? booth.engine?.env ?? booth.get_boothEnv();
            if (env?.facts == null)
                return fields;

            string paperId = paper.idWithIndex ?? paper.def.id;
            Game::play.day.PaperNav nav = null;
            try
            {
                nav = new Game::play.day.PaperNav(env, paper.def, paperId);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not create paper navigation for {paperId}: {ex.Message}");
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int pageIndex = 0; pageIndex < paper.def.pages.length; pageIndex++)
            {
                try
                {
                    if (nav != null && !nav.hasPage(pageIndex))
                        continue;

                    var page = ((Il2CppObjectBase)paper.def.pages[pageIndex])
                        .Cast<Game::data.Page>();
                    if (page?.marks == null)
                        continue;

                    for (int markIndex = 0; markIndex < page.marks.length; markIndex++)
                    {
                        try
                        {
                            var mark = ((Il2CppObjectBase)page.marks[markIndex])
                                .Cast<Game::data.Mark>();
                            if (mark == null || !mark.inspectable)
                                continue;
                            if (mark.link == "#next" || mark.link == "#prev")
                                continue;
                            if (!string.IsNullOrEmpty(mark.link) &&
                                !mark.link.StartsWith("#", StringComparison.Ordinal) &&
                                nav != null && !nav.hasPageFromId(mark.link))
                                continue;

                            string factId = mark.getFactId();
                            string target = mark.getProxiedFactId();
                            if (string.IsNullOrWhiteSpace(target))
                                target = factId;
                            if (string.IsNullOrWhiteSpace(target) &&
                                !string.IsNullOrWhiteSpace(mark.text) &&
                                mark.text.StartsWith("$", StringComparison.Ordinal))
                                target = mark.text.Substring(1);
                            if (string.IsNullOrWhiteSpace(target) &&
                                !string.IsNullOrWhiteSpace(mark.imageName) &&
                                mark.imageName.StartsWith("$", StringComparison.Ordinal))
                                target = mark.imageName.Substring(1);
                            if (string.IsNullOrWhiteSpace(target))
                                continue;

                            string transcriptPath = null;
                            bool isTranscript = string.Equals(paper.def?.id, "Transcript",
                                StringComparison.OrdinalIgnoreCase);
                            if (isTranscript)
                            {
                                // Transcript marks are named Speech0, Speech1, ...
                                // in PaperDef, but those are positions rather than
                                // selectable fact paths. Ask the native environment
                                // for the actual Speech/... or Traveler/... path.
                                string transcriptMark = !string.IsNullOrWhiteSpace(factId)
                                    ? factId : target;
                                try
                                {
                                    transcriptPath = env.getTranscriptFactPath(transcriptMark);
                                    if (!IsTranscriptFactPath(transcriptPath) &&
                                        !string.Equals(transcriptMark, target, StringComparison.Ordinal))
                                        transcriptPath = env.getTranscriptFactPath(target);
                                }
                                catch (Exception ex)
                                {
                                    Plugin.Log.LogWarning($"Could not resolve transcript mark {transcriptMark}: {ex.Message}");
                                }
                            }

                            string remappedTarget = env.getRemappedFactId(target);
                            bool hasTranscriptPath = IsTranscriptFactPath(transcriptPath);
                            string path = hasTranscriptPath
                                ? transcriptPath
                                : $"{paperId}/{remappedTarget}";
                            if (!seen.Add(path))
                                continue;

                            string valueFact = factId;
                            if (string.IsNullOrWhiteSpace(valueFact))
                                valueFact = target;
                            string value = null;
                            if (hasTranscriptPath)
                            {
                                value = GetFactValueText(env, transcriptPath);
                            }
                            else
                            {
                                string remappedValueFact = env.getRemappedFactId(valueFact);
                                try
                                {
                                    value = env.getLocalizedText(paperId, remappedValueFact);
                                }
                                catch (Exception)
                                {
                                }

                                if (string.IsNullOrWhiteSpace(value))
                                {
                                    var factValue = env.facts.getValue($"{paperId}/{remappedValueFact}");
                                    value = env.facts.getValueLocalizedText(
                                        $"{paperId}/{remappedValueFact}", factValue?.text);
                                    if (string.IsNullOrWhiteSpace(value))
                                        value = factValue?.localizedText ?? factValue?.text;
                                }
                            }

                            if (string.IsNullOrWhiteSpace(value) &&
                                !string.IsNullOrWhiteSpace(mark.text) &&
                                !mark.text.StartsWith("$", StringComparison.Ordinal))
                                value = mark.text;

                            if (mark.type is Game::data.MarkType_IMAGE)
                                value = "(picture)";
                            else if (mark.type is Game::data.MarkType_EMBLEM)
                                value = "(seal)";
                            if (string.IsNullOrWhiteSpace(value))
                                value = "(no text)";

                            fields.Add(new InspectableField(path, OneLine(value), page.id, pageIndex));
                        }
                        catch (Exception ex)
                        {
                            Plugin.Log.LogWarning($"Could not read inspectable mark on {paperId}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Could not read paper page {paperId}/{pageIndex}: {ex.Message}");
                }
            }

            AddPassportCountryAlias(booth, paper, env, paperId, fields, seen);
            return fields;
        }

        private static void AddPassportCountryAlias(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper,
            Game::play.day.BoothEnv env,
            string paperId,
            List<InspectableField> fields,
            HashSet<string> seen)
        {
            if (!string.Equals(paper?.def?.id, "Passport", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(paperId))
                return;

            // The native country mark is proxied through the whole passport
            // inspectable. Expose a catalog-level alias without changing the
            // native UI array, then resolve it to that native target on use.
            string path = $"{paperId}/Country";
            if (!seen.Add(path))
                return;

            string country = paper.def?.nation;
            if (string.IsNullOrWhiteSpace(country))
                country = env?.traveler?.nationality;
            if (string.IsNullOrWhiteSpace(country))
                country = booth.travelerEnt?.traveler?.nationality;
            if (string.IsNullOrWhiteSpace(country))
            {
                try
                {
                    var value = env?.facts?.getValue("Traveler/Nationality");
                    country = value?.localizedText;
                    if (string.IsNullOrWhiteSpace(country))
                        country = value?.text;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Could not read passport country alias: {ex.Message}");
                }
            }

            fields.Add(new InspectableField(path, OneLine(country), "passport", -1));
        }

        private static bool TryResolvePassportCountryAlias(
            Game::play.day.booth.Booth booth,
            string requested,
            out string target)
        {
            target = null;
            string normalized = NormalizeRequestedPath(requested);
            if (string.IsNullOrWhiteSpace(normalized))
                return false;

            int slash = normalized.IndexOf('/');
            if (slash <= 0 || slash != normalized.LastIndexOf('/'))
                return false;

            string root = normalized.Substring(0, slash);
            string field = normalized.Substring(slash + 1);
            bool isPassportRoot = string.Equals(root, "Passport", StringComparison.OrdinalIgnoreCase) ||
                (root.StartsWith("Passport_", StringComparison.OrdinalIgnoreCase) &&
                 root.Length > "Passport_".Length &&
                 root.Substring("Passport_".Length).All(char.IsDigit));
            if (!isPassportRoot ||
                !string.Equals(field, "Country", StringComparison.OrdinalIgnoreCase))
                return false;

            // The missing-document check runs before path resolution. Return
            // null here as well if this alias is requested without its paper.
            if (FindPaper(booth, root) == null)
                return true;

            target = string.Equals(root, "Passport", StringComparison.OrdinalIgnoreCase)
                ? PassportCountryTargetPath
                : root;
            return true;
        }

        internal static List<InspectableField> GetRulebookFields(
            Game::play.day.booth.Booth booth)
        {
            var rules = FindPaper(booth, "Rules");
            if (rules == null)
                return new List<InspectableField>();
            return GetFields(booth, rules).Where(field =>
                field.Path.StartsWith("Rules/", StringComparison.Ordinal)).ToList();
        }

        internal static List<string> GetAllPaths(Game::play.day.booth.Booth booth)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (booth?.day == null)
                return new List<string>();

            var env = booth.engine?.env ?? booth.get_boothEnv();
            foreach (var paper in GetPapers(booth))
            {
                foreach (var field in GetFields(booth, paper))
                    paths.Add(field.Path);

                // A whole paper can be inspected when a required seal is absent.
                try
                {
                    string id = paper.idWithIndex ?? paper.def?.id;
                    if (!string.IsNullOrWhiteSpace(id) && env?.autoCanInspectFactPath(id) == true)
                        paths.Add(id);
                }
                catch (Exception)
                {
                }
            }

            string[] boothPaths =
            {
                "Booth/Counter", "Booth/Face", "Booth/Clock", "Booth/Weight",
                "Booth/Height", "Bulletin/Criminal0", "Bulletin/Criminal1",
                "Bulletin/Criminal2", "Transcript"
            };
            foreach (string path in boothPaths)
            {
                try
                {
                    if (env?.autoCanInspectFactPath(path) == true)
                        paths.Add(path);
                }
                catch (Exception)
                {
                }
            }

            // Include anything the native booth currently exposes, including
            // custom items which do not have a normal PaperDef page.
            try
            {
                var visible = booth.getAllVisibleInspectables(null);
                if (visible != null)
                {
                    for (int i = 0; i < visible.length; i++)
                    {
                        var item = ((Il2CppObjectBase)visible[i])
                            .Cast<Game::play.day.booth.Inspectable>();
                        if (item?.selectable == true && !string.IsNullOrWhiteSpace(item.factPath))
                            paths.Add(item.factPath);
                    }
                }
            }
            catch (Exception)
            {
            }

            return paths.OrderBy(path => path, StringComparer.Ordinal).ToList();
        }

        private static string GetFactValueText(
            Game::play.day.BoothEnv env, string path)
        {
            if (env == null || string.IsNullOrWhiteSpace(path))
                return null;
            try
            {
                string value = env.getFactValueText(path, string.Empty);
                if (!string.IsNullOrWhiteSpace(value))
                    return OneLine(value);
            }
            catch (Exception)
            {
            }
            try
            {
                var factValue = env.facts?.getValue(path);
                string value = env.facts?.getValueLocalizedText(path, factValue?.text);
                if (string.IsNullOrWhiteSpace(value))
                    value = factValue?.localizedText ?? factValue?.text;
                return OneLine(value);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool IsTranscriptFactPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            int slash = path.IndexOf('/');
            if (slash <= 0 || slash == path.Length - 1)
                return false;
            string root = path.Substring(0, slash);
            return string.Equals(root, "Speech", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, "Traveler", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldIncludeDiscrepancyPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            path = path.Replace('\\', '/');
            int slash = path.IndexOf('/');
            string root = slash < 0 ? path : path.Substring(0, slash);
            string field = slash < 0 ? string.Empty : path.Substring(slash + 1);

            // Citation papers and all of their marks are not comparison
            // evidence, including indexed paths such as Citation_1/Message.
            if (CitationContextPatch.IsCitationId(path))
                return false;

            // Only the three criminal bulletin photographs are useful here.
            if (string.Equals(root, "Bulletin", StringComparison.OrdinalIgnoreCase))
                return string.Equals(path, "Bulletin/Criminal0", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, "Bulletin/Criminal1", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, "Bulletin/Criminal2", StringComparison.OrdinalIgnoreCase);

            // Plaques, the Arskickers paper, and key items are not traveller
            // documents or rules that need to be compared.
            if (root.StartsWith("Plaque", StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith("Arskickers", StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith("Key", StringComparison.OrdinalIgnoreCase))
                return false;

            // Keep actual rules, but not the raw book or upgrade/navigation
            // marks. Both singular and plural native roots occur in saves.
            if (string.Equals(path, "Rules", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "Rule", StringComparison.OrdinalIgnoreCase))
                return false;
            if ((string.Equals(root, "Rules", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(root, "Rule", StringComparison.OrdinalIgnoreCase)) &&
                field.StartsWith("Upgrade", StringComparison.OrdinalIgnoreCase))
                return false;

            // Transcript entries are added below with friendly labels. Do not
            // expose synthetic Transcript/SpeechN paths or raw speech facts.
            if (string.Equals(root, "Transcript", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, "Speech", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, "Traveler", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        private static bool TryGetTranscriptPosition(string path, out int index)
        {
            index = -1;
            if (string.IsNullOrWhiteSpace(path))
                return false;
            int slash = path.IndexOf('/');
            if (slash <= 0 ||
                !string.Equals(path.Substring(0, slash), "Transcript",
                    StringComparison.OrdinalIgnoreCase))
                return false;
            string field = path.Substring(slash + 1);
            if (!field.StartsWith("Speech", StringComparison.OrdinalIgnoreCase))
                return false;
            string number = field.Substring("Speech".Length);
            return number.Length > 0 && number.All(char.IsDigit) &&
                int.TryParse(number, out index) && index >= 0;
        }

        private static string FriendlyFieldName(string field)
        {
            switch (field?.ToLowerInvariant())
            {
                case "name": return "name";
                case "purpose": return "purpose";
                case "duration": return "duration";
                case "idnumber": return "ID number";
                case "birthdate": return "date of birth";
                case "expirationdate": return "expiration date";
                case "issuingcity": return "issuing city";
                case "usedate": return "valid on";
            }

            var chars = new List<char>();
            for (int i = 0; i < (field?.Length ?? 0); i++)
            {
                char c = field[i];
                if (i > 0 && char.IsUpper(c) &&
                    (char.IsLower(field[i - 1]) || char.IsDigit(field[i - 1])) &&
                    chars.Count > 0 && chars[chars.Count - 1] != ' ')
                    chars.Add(' ');
                chars.Add(c);
            }
            return new string(chars.ToArray()).ToLowerInvariant();
        }

        private static string TranscriptOptionLabel(int index, string path)
        {
            int slash = path.LastIndexOf('/');
            string root = slash < 0 ? path : path.Substring(0, slash);
            string field = slash < 0 ? path : path.Substring(slash + 1);
            string prefix = string.Equals(root, "Traveler", StringComparison.OrdinalIgnoreCase)
                ? "corrected " : "speech ";
            return $"Transcript / Speech{index} ({prefix}{FriendlyFieldName(field)})";
        }

        private static void AddDiscrepancyOption(
            List<DiscrepancyOption> options, HashSet<string> labels,
            string path, string label)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(label) ||
                !labels.Add(label))
                return;
            options.Add(new DiscrepancyOption(path, label));
        }

        internal static List<DiscrepancyOption> GetDiscrepancyOptions(
            Game::play.day.booth.Booth booth)
        {
            var options = new List<DiscrepancyOption>();
            var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allPaths = GetAllPaths(booth);
            foreach (string path in allPaths)
            {
                if (ShouldIncludeDiscrepancyPath(path))
                    AddDiscrepancyOption(options, labels, path, path);
            }

            var env = booth?.engine?.env ?? booth?.get_boothEnv();
            bool hasTraveler = env?.traveler != null || booth?.travelerEnt?.traveler != null;
            var transcriptPaths = env?.transcriptFactPaths;
            if (transcriptPaths != null && hasTraveler)
            {
                for (int i = 0; i < transcriptPaths.length; i++)
                {
                    string path = transcriptPaths[i]?.ToString();
                    if (IsTranscriptFactPath(path))
                        AddDiscrepancyOption(options, labels, path,
                            TranscriptOptionLabel(i, path));
                }
            }

            // If a paper has not opened its transcript page yet, its native
            // fact array may still be empty. Resolve any SpeechN positions
            // exposed by the paper definition through the same native API.
            foreach (string path in allPaths)
            {
                if (!hasTraveler || !TryGetTranscriptPosition(path, out int index))
                    continue;
                string field = path.Substring(path.IndexOf('/') + 1);
                try
                {
                    string mapped = env?.getTranscriptFactPath(field);
                    if (IsTranscriptFactPath(mapped))
                        AddDiscrepancyOption(options, labels, mapped,
                            TranscriptOptionLabel(index, mapped));
                }
                catch (Exception)
                {
                }
            }

            return options.OrderBy(option => option.Label, StringComparer.Ordinal).ToList();
        }

        private static int signatureTick;
        private static int signatureDay = -1;
        private static IntPtr signatureBooth;
        private static IntPtr signatureTraveler;
        private static int signaturePaperCount = -1;
        private static string signatureCache;

        internal static string GetSignature(
            Game::play.day.booth.Booth booth, bool force = false)
        {
            // Paper definitions are comparatively expensive to walk. Registration
            // only needs a fresh signature a few times per second; validation and
            // execution still resolve names against the live catalog.
            int now = Environment.TickCount;
            int paperCount = booth?.papers?.length ?? 0;
            var traveler = booth?.engine?.env?.traveler ?? booth?.get_boothEnv()?.traveler;
            IntPtr travelerPointer = traveler?.Pointer ?? IntPtr.Zero;
            if (!force && signatureCache != null && now - signatureTick < 250 &&
                signatureDay == booth?.day?.id && signatureBooth == booth?.Pointer &&
                signatureTraveler == travelerPointer && signaturePaperCount == paperCount)
                return signatureCache;

            signatureTick = now;
            signatureDay = booth?.day?.id ?? -1;
            signatureBooth = booth?.Pointer ?? IntPtr.Zero;
            signatureTraveler = travelerPointer;
            signaturePaperCount = paperCount;
            // Only changes to options exposed by match_discrepancy should
            // re-register it. In particular, excluded plaques, keys, and
            // bulletin navigation must not cause registration churn.
            if (Plugin.debug_match_discrepancy_enum_schema)
            {
                signatureCache = "enum|" + string.Join("|", GetDiscrepancyOptions(booth)
                    .Select(option => option.Label + "=>" + option.Path));
            }
            else
            {
                // Plain strings do not need a new schema when speech arrives.
                // Keep the existing document/rule catalog refresh, but do not
                // let excluded or transcript-only positions cause churn.
                signatureCache = "strings|" + string.Join("|", GetAllPaths(booth)
                    .Where(ShouldIncludeDiscrepancyPath));
            }
            return signatureCache;
        }

        internal static string NormalizeRequestedPath(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            // Players may type "Entry Permit / ExpirationDate" or change
            // casing. Keep the native path's canonical casing for execution,
            // but ignore whitespace and case while resolving it.
            var withoutWhitespace = new string(name.Where(c => !char.IsWhiteSpace(c)).ToArray());
            return withoutWhitespace.Trim().Trim('[', ']').Trim().Replace('\\', '/');
        }

        internal static string GetMissingDocumentError(
            Game::play.day.booth.Booth booth, string first, string second)
        {
            foreach (string requested in new[] { first, second })
            {
                if (string.IsNullOrWhiteSpace(requested))
                    continue;
                string normalized = NormalizeRequestedPath(requested);
                int slash = normalized.IndexOf('/');
                if (slash <= 0 || slash == normalized.Length - 1)
                    continue;

                string root = normalized.Substring(0, slash);
                if (IsNonDocumentRoot(root) || FindPaper(booth, root) != null)
                    continue;
                if (!IsKnownDocumentRoot(root) && !WasExpectedPaper(booth, root))
                    continue;

                return $"[{root}] is not available for this traveller, so the discrepancy cannot be checked. Provide the document first.";
            }
            return null;
        }

        private static bool IsNonDocumentRoot(string root)
        {
            return string.Equals(root, "Booth", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, "Bulletin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, "Rules", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, "Transcript", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, "Speech", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, "Traveler", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, "IdentityRecord", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsKnownDocumentRoot(string root)
        {
            string[] known =
            {
                "Passport", "EntryPermit", "EntryTicket", "IdSupplement", "IdCard",
                "WorkPermit", "DiplomaticAuth", "AsylumGrant", "AccessPermit", "Visa",
                "BizCard", "BusinessCard", "Fingerprints", "FingerprintsBlank", "Photo"
            };
            string baseRoot = root;
            while (baseRoot.Length > 0 && char.IsDigit(baseRoot[baseRoot.Length - 1]))
                baseRoot = baseRoot.Substring(0, baseRoot.Length - 1);
            baseRoot = baseRoot.TrimEnd('_');
            return Array.Exists(known, id =>
                string.Equals(id, baseRoot, StringComparison.OrdinalIgnoreCase));
        }

        private static bool WasExpectedPaper(
            Game::play.day.booth.Booth booth, string root)
        {
            try
            {
                var env = booth?.engine?.env ?? booth?.get_boothEnv();
                if (env?.hadPaper(root) == true)
                    return true;
                var ids = env?.traveler?.initialPaperIds;
                var node = ids?.h;
                for (int i = 0; node != null && i < 100; i++)
                {
                    string id = node.item?.ToString();
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        node = node.next;
                        continue;
                    }
                    if (string.Equals(id, root, StringComparison.OrdinalIgnoreCase) ||
                        (id.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                         id.Length > root.Length &&
                         id.Substring(root.Length).TrimStart('_').All(char.IsDigit)))
                        return true;
                    node = node.next;
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        internal static string ResolvePath(Game::play.day.booth.Booth booth, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            string requested = NormalizeRequestedPath(name);
            if (string.IsNullOrWhiteSpace(requested))
                return null;

            // Resolve native aliases before matching display labels. The enum
            // catalog also contains Passport/Country as a label, but the native
            // inspectable and comparison planner use the whole Passport fact.
            if (TryResolvePassportCountryAlias(booth, requested, out string aliasTarget))
                return aliasTarget;

            // Enum mode exposes friendly transcript labels. Normalize both
            // sides so the existing whitespace/case-insensitive argument
            // handling also works for those labels.
            var labeledOption = GetDiscrepancyOptions(booth).FirstOrDefault(option =>
                string.Equals(NormalizeRequestedPath(option.Label), requested,
                    StringComparison.OrdinalIgnoreCase));
            if (labeledOption != null)
                return labeledOption.Path;

            // Also accept the old synthetic native spelling and translate it
            // through the game's own transcriptFactPaths mapping.
            if (TryGetTranscriptPosition(requested, out _))
            {
                string transcriptField = requested.Substring(requested.IndexOf('/') + 1);
                try
                {
                    var env = booth?.engine?.env ?? booth?.get_boothEnv();
                    string mapped = env?.getTranscriptFactPath(transcriptField);
                    if (IsTranscriptFactPath(mapped))
                        return mapped;
                }
                catch (Exception)
                {
                }
            }

            var paths = GetAllPaths(booth);
            var exact = paths.FirstOrDefault(path =>
                string.Equals(NormalizeRequestedPath(path), requested, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return exact;

            int slash = requested.IndexOf('/');
            if (slash <= 0 || slash == requested.Length - 1)
                return null;

            // Paper definitions and native visible inspectables do not always
            // expose inner document marks before inspection. The fact map still
            // contains those values, so accept a typed native path even when it
            // was omitted from GetAllPaths (for example Passport/ExpirationDate).
            try
            {
                var env = booth?.engine?.env ?? booth?.get_boothEnv();
                if (env?.facts?.getValue(requested) != null)
                    return requested;

                // The fact map is the fallback for fields omitted from the
                // visible catalog. Find its canonical key case-insensitively
                // instead of passing the player's spelling to native code.
                var map = env?.facts?.facts;
                if (map?._keys != null)
                {
                    for (int i = 0; i < map._keys.Length; i++)
                    {
                        string path = map._keys[i]?.ToString();
                        if (string.Equals(NormalizeRequestedPath(path), requested,
                            StringComparison.OrdinalIgnoreCase))
                            return path;
                    }
                }
            }
            catch (Exception)
            {
            }

            string root = requested.Substring(0, slash);
            string field = requested.Substring(slash + 1);
            string canonicalField;
            if (!FieldAliases.TryGetValue(field, out canonicalField))
                canonicalField = field;

            string aliased = $"{root}/{canonicalField}";
            var aliasMatch = paths.FirstOrDefault(path =>
                string.Equals(path, aliased, StringComparison.OrdinalIgnoreCase));
            if (aliasMatch != null)
                return aliasMatch;

            // Also accept lower-camel versions of ordinary native field names.
            var normalizedMatch = paths.FirstOrDefault(path =>
            {
                int pathSlash = path.IndexOf('/');
                return pathSlash > 0 &&
                    string.Equals(path.Substring(0, pathSlash), root,
                        StringComparison.OrdinalIgnoreCase) &&
                    NormalizeField(path.Substring(pathSlash + 1)) == NormalizeField(field);
            });
            return normalizedMatch;
        }

        private static string NormalizeField(string field)
        {
            return new string(field.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        }

        private static readonly string[] AlwaysAvailableCounterPaths =
        {
            "Booth/Counter", "Booth/Face", "Booth/Clock", "Booth/Weight", "Booth/Height"
        };

        internal static string CounterInspectableTags => string.Join(", ",
            AlwaysAvailableCounterPaths.Select(path => $"[{path}]"));

        internal static string GetPaperInspectableTags(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            string paperId = paper?.idWithIndex ?? paper?.def?.id;
            if (string.IsNullOrWhiteSpace(paperId))
                return string.Empty;

            bool isTranscript = string.Equals(paper.def?.id, "Transcript",
                StringComparison.OrdinalIgnoreCase);
            if (isTranscript)
            {
                // Use the same native mapping as match_discrepancy. In
                // particular, never print synthetic Transcript/SpeechN tags.
                return string.Join(", ", GetDiscrepancyOptions(booth)
                    .Where(option => IsTranscriptFactPath(option.Path))
                    .Select(option => option.Path)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(path => $"[{path}]"));
            }

            var paths = new List<string>();
            string prefix = paperId + "/";
            try
            {
                foreach (var field in GetFields(booth, paper))
                {
                    if (field.Path?.StartsWith(prefix, StringComparison.Ordinal) == true)
                        paths.Add(field.Path);
                }

                var visible = booth?.getAllVisibleInspectables(null);
                if (visible != null)
                {
                    for (int i = 0; i < visible.length; i++)
                    {
                        var item = ((Il2CppObjectBase)visible[i])
                            .Cast<Game::play.day.booth.Inspectable>();
                        if (item?.selectable == true &&
                            item.factPath?.StartsWith(prefix, StringComparison.Ordinal) == true)
                            paths.Add(item.factPath);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not enumerate inspectable tags for {paperId}: {ex.Message}");
            }

            return string.Join(", ", paths.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path => $"[{path}]"));
        }

        internal static string FormatContext(string path, string text)
        {
            return string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(text)
                ? text
                : $"[{path}] {text}";
        }

        internal static void SendRules(
            Game::play.day.booth.Booth booth,
            bool appendCheckRulesHint = false,
            bool silent = true)
        {
            var fields = GetRulebookFields(booth)
                .Where(ShouldShowRulebookField)
                .ToList();
            string message;
            if (fields.Count == 0)
            {
                message = "No inspectable rulebook fields are currently available.";
            }
            else
            {
                var lines = fields.Select(field =>
                    $"[{field.Path}] {FormatRulebookValue(field)}");
                message = "Rules in effect today (inspectable fields):\n" +
                    string.Join("\n", lines);
            }

            if (appendCheckRulesHint)
                message += "\nUse check_rules to check the rules again";

            string source = appendCheckRulesHint ? "day-start rules" : "check rules";
            Plugin.Log.LogInfo($"{source}: sending {fields.Count} visible native inspectable rulebook fields without opening the book.");
            NeuroContext.Support(message, silent: silent);
        }

        private static bool ShouldShowRulebookField(InspectableField field)
        {
            string name = RulebookFieldName(field);

            // The single issuing-city position and upgrade marks are rulebook
            // navigation/location helpers, not rules the player needs to read.
            if (string.Equals(name, "IssuingCity", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Upgrade", StringComparison.OrdinalIgnoreCase))
                return false;

            // These two native fields are image-only seals. Keep them and give
            // them useful descriptions below instead of hiding them as blanks.
            if (IsMoaOrMolSeal(name))
                return true;

            // Blank marks such as Rule8/Rule9 are hidden rule slots, not rules
            // currently in effect. Do not expose them as '(no text)' entries.
            return !string.IsNullOrWhiteSpace(field.Value) &&
                !string.Equals(field.Value, "(no text)", StringComparison.OrdinalIgnoreCase);
        }

        private static string FormatRulebookValue(InspectableField field)
        {
            string name = RulebookFieldName(field);
            if (string.Equals(name, "SealsMoa", StringComparison.OrdinalIgnoreCase))
                return "(image of MOA seal)";
            if (string.Equals(name, "SealsMol", StringComparison.OrdinalIgnoreCase))
                return "(image of MOL seal)";

            // Native image marks may expose either the .png fact text or a
            // generic '(picture)'/'(seal)' placeholder. Never show a filename
            // or a technical placeholder in the player-facing rule dump.
            if (IsPng(field.Value) ||
                string.Equals(field.Value, "(picture)", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(field.Value, "(seal)", StringComparison.OrdinalIgnoreCase))
                return DescribeRulebookImage(IsPng(field.Value) ? field.Value : name);

            return field.Value;
        }

        private static string RulebookFieldName(InspectableField field)
        {
            int slash = field.Path?.IndexOf('/') ?? -1;
            return slash >= 0 ? field.Path.Substring(slash + 1) : field.Path ?? string.Empty;
        }

        private static bool IsMoaOrMolSeal(string name)
        {
            return string.Equals(name, "SealsMoa", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "SealsMol", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPng(string value)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                value.Trim().EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        }

        private static string DescribeRulebookImage(string imageName)
        {
            string name = imageName ?? string.Empty;
            int slash = name.LastIndexOf('/');
            if (slash >= 0)
                name = name.Substring(slash + 1);
            if (IsPng(name))
                name = name.Substring(0, name.Length - 4);

            // Use the same player-facing wording for all diplomatic seals and
            // the other seal images, rather than exposing internal filenames.
            if (name.IndexOf("Seal", StringComparison.OrdinalIgnoreCase) >= 0)
                return "(image of the seal)";
            if (name.StartsWith("Passport", StringComparison.OrdinalIgnoreCase))
                return "(image of the passport)";
            if (name.IndexOf("DiploAccess", StringComparison.OrdinalIgnoreCase) >= 0)
                return "(image of diplomatic access)";

            // Fallback for future native image marks: turn FooBar-Baz.png into
            // '(image of Foo Bar Baz)' instead of leaking the asset name.
            var subject = new List<char>();
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c == '-' || c == '_' || char.IsWhiteSpace(c))
                {
                    if (subject.Count > 0 && subject[subject.Count - 1] != ' ')
                        subject.Add(' ');
                    continue;
                }
                if (i > 0 && char.IsUpper(c) &&
                    (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])) &&
                    subject.Count > 0 && subject[subject.Count - 1] != ' ')
                    subject.Add(' ');
                subject.Add(c);
            }
            string description = new string(subject.ToArray()).Trim();
            if (string.IsNullOrWhiteSpace(description))
                description = "image";
            return $"(image of {description})";
        }

        private static string OneLine(string value)
        {
            return (value ?? string.Empty)
                .Replace("<br>", " ")
                .Replace("\r", string.Empty)
                .Replace("\n", " ")
                .Trim();
        }
    }

    internal sealed class CheckRulesAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public CheckRulesAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => ActionNames.Normalize("check rules");
        protected override string Description =>
            "Dump every inspectable rulebook field without opening the rulebook.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return InspectableActionManager.CanUse(booth)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("The rulebook is not currently available.");
        }

        protected override void Execute()
        {
            InspectableCatalog.SendRules(booth);
        }
    }

    internal sealed class CheckDiscrepancyData
    {
        public string First { get; set; }
        public string Second { get; set; }
    }

    internal sealed class CheckDiscrepancyAction : NeuroAction<CheckDiscrepancyData>
    {
        private readonly Game::play.day.booth.Booth booth;

        public CheckDiscrepancyAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => ActionNames.Normalize("Match discrepancy");
        protected override string Description =>
            "Open inspection mode and compare two inspectables entered as first and second.\n" +
            "For example: first=Booth/Clock, second=Passport/ExpirationDate.\n" +
            "Transcript choices are labeled by speech position and fact, such as Transcript / Speech0 (speech purpose).\n" +
            "Inspectables that are always available (Counter group): " +
            InspectableCatalog.CounterInspectableTags +
            "\n(you can use check_rules action to get correct rules labels to match)";

        protected override JsonSchema Schema
        {
            get
            {
                // The default remains a plain string so valid fields omitted
                // from a temporarily visible catalog can still be typed. The
                // debug flag opts into the filtered current catalog as enums.
                JsonSchema pathSchema = QJS.Type(JsonSchemaType.String);
                if (Plugin.debug_match_discrepancy_enum_schema)
                {
                    var options = InspectableCatalog.GetDiscrepancyOptions(booth);
                    if (options.Count > 0)
                        pathSchema = QJS.Enum(options.Select(option => option.Label));
                }

                return new JsonSchema
                {
                    Type = JsonSchemaType.Object,
                    Required = new List<string> { "first", "second" },
                    Properties = new Dictionary<string, JsonSchema>
                    {
                        ["first"] = pathSchema,
                        ["second"] = pathSchema
                    }
                };
            }
        }

        private static string GetArgument(ActionJData actionData, params string[] names)
        {
            if (actionData?.Data is Newtonsoft.Json.Linq.JObject obj)
            {
                foreach (var property in obj.Properties())
                {
                    if (names.Any(name => string.Equals(property.Name.Trim(), name,
                        StringComparison.OrdinalIgnoreCase)))
                        return property.Value?.ToString();
                }
            }
            return null;
        }

        protected override ExecutionResult Validate(ActionJData actionData,
            out CheckDiscrepancyData parsedData)
        {
            parsedData = null;
            string first = GetArgument(actionData, "first", "firstFact", "fact1");
            string second = GetArgument(actionData, "second", "secondFact", "fact2");
            first = InspectableCatalog.NormalizeRequestedPath(first);
            second = InspectableCatalog.NormalizeRequestedPath(second);

            string missingDocument = InspectableCatalog.GetMissingDocumentError(
                booth, first, second);
            if (missingDocument != null)
                return ExecutionResult.Failure(missingDocument);

            string canonicalFirst = InspectableCatalog.ResolvePath(booth, first);
            string canonicalSecond = InspectableCatalog.ResolvePath(booth, second);
            if (canonicalFirst == null || canonicalSecond == null)
                return ExecutionResult.Failure(
                    "Enter two existing native inspectable paths, for example first=Booth/Clock and second=Passport/ExpirationDate.");
            if (string.Equals(canonicalFirst, canonicalSecond, StringComparison.OrdinalIgnoreCase))
                return ExecutionResult.Failure("Choose two different inspectable names.");
            if (!InspectionModeManager.CanStartComparison(booth))
                return ExecutionResult.Failure("Inspection mode is not currently available.");

            parsedData = new CheckDiscrepancyData
            {
                First = canonicalFirst,
                Second = canonicalSecond
            };
            return ExecutionResult.Success("Processing...");
        }

        protected override void Execute(CheckDiscrepancyData parsedData)
        {
            InspectionModeManager.StartComparison(booth, parsedData.First, parsedData.Second);
        }
    }

    internal static class InspectableActionManager
    {
        private static readonly List<INeuroAction> registeredActions = new();
        private static int registeredDayId = -1;
        private static IntPtr registeredBoothPointer;
        private static IntPtr registeredRulesPointer;
        private static IntPtr registeredTravelerPointer;
        private static string registeredSignature;
        private static bool discrepancyRefreshPending;

        private static bool HasRulesAction =>
            registeredActions.Any(action => action is CheckRulesAction);

        private static bool HasDiscrepancyAction =>
            registeredActions.Any(action => action is CheckDiscrepancyAction);

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void Track( Game::play.day.booth.Booth __instance)
        {
            try
            {
                string blockReason = GetRegistrationBlockReason(__instance);
                if (blockReason != null)
                {
                    Unregister(blockReason);
                    return;
                }

                // The rulebook paper definition is enough for check rules.
                // Its deskItem can legitimately be null while the book is
                // docked or being inspected; that must not remove either action.
                var rules = InspectableCatalog.FindPaper(__instance, "Rules");
                var connection = WebsocketConnection.Instance;
                if (connection == null)
                {
                    Unregister("websocket connection is unavailable");
                    return;
                }
                IntPtr rulesPointer = rules?.Pointer ?? IntPtr.Zero;

                var traveler = __instance.engine?.env?.traveler ?? __instance.get_boothEnv()?.traveler;
                IntPtr travelerPointer = traveler?.Pointer ?? IntPtr.Zero;

                if (registeredActions.Count > 0 &&
                    (registeredDayId != __instance.day.id ||
                     registeredBoothPointer != __instance.Pointer ||
                     registeredRulesPointer != rulesPointer))
                {
                    Unregister("booth, day, or rulebook changed");
                }

                if (HasDiscrepancyAction && registeredTravelerPointer != travelerPointer)
                    UnregisterDiscrepancy("traveller changed");

                // RegisterActions merges with an already queued registration
                // of the same name. Wait until queued unregister/register
                // messages have drained before replacing an action, otherwise
                // the queue can send the new register before the old unregister.
                if (!HasRulesAction && connection.messageQueue != null &&
                    connection.messageQueue.Count > 0)
                    return;

                if (!HasRulesAction)
                {
                    var rulesAction = new CheckRulesAction(__instance);
                    NeuroActionHandler.RegisterActions(rulesAction);
                    registeredActions.Add(rulesAction);
                    registeredDayId = __instance.day.id;
                    registeredBoothPointer = __instance.Pointer;
                    registeredRulesPointer = rulesPointer;
                    Plugin.Log.LogInfo("Registered player action 'check_rules'.");
                }

                // Rules can be used before the traveller arrives. The
                // discrepancy schema should normally be built from the
                // documents that are actually present on the desk. The
                // three-second fallback also covers travellers with no papers.
                if (!DocumentActionManager.HasTravellerDocumentsOrArrivalTimedOut(__instance))
                {
                    if (HasDiscrepancyAction)
                        UnregisterDiscrepancy("traveller documents are not available");
                    registeredSignature = null;
                    registeredTravelerPointer = IntPtr.Zero;
                    discrepancyRefreshPending = false;
                    return;
                }

                string signature = InspectableCatalog.GetSignature(__instance,
                    force: !HasDiscrepancyAction && !discrepancyRefreshPending);
                if (HasDiscrepancyAction && registeredSignature == signature &&
                    !discrepancyRefreshPending)
                    return;

                if (connection.messageQueue != null && connection.messageQueue.Count > 0)
                {
                    discrepancyRefreshPending = true;
                    return;
                }

                // The SDK replaces same-name actions internally but only sends
                // actions/register. Explicitly unregister the old schema first;
                // the queue was empty above, so unregister precedes register.
                if (HasDiscrepancyAction)
                    UnregisterDiscrepancy("discrepancy catalog changed");

                var discrepancyAction = new CheckDiscrepancyAction(__instance);
                NeuroActionHandler.RegisterActions(discrepancyAction);
                registeredActions.Add(discrepancyAction);
                registeredDayId = __instance.day.id;
                registeredBoothPointer = __instance.Pointer;
                registeredRulesPointer = rulesPointer;
                registeredTravelerPointer = travelerPointer;
                registeredSignature = signature;
                discrepancyRefreshPending = false;
                Plugin.Log.LogInfo("Registered player action 'match_discrepancy'.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Inspectable action registration failed: {ex.Message}");
                Unregister("registration exception");
            }
        }

        internal static bool CanUse(Game::play.day.booth.Booth booth)
        {
            return !ActionSuspension.IsSuspended && booth?.day != null &&
                StartDayActionManager.CanRegisterDayActions(booth.day.id) &&
                !GiveBackActionManager.IsAwaitingNextTraveler;
        }

        private static string GetRegistrationBlockReason(
            Game::play.day.booth.Booth booth)
        {
            if (ActionSuspension.IsForcedChoiceActive)
                return "accepted forced choice is final";
            if (ActionSuspension.IsSuspended &&
                !InspectionModeManager.IsAutomaticComparisonActive)
                return "action suspension";
            if (booth?.day == null)
                return "day is unavailable";
            if (!StartDayActionManager.CanRegisterDayActions(booth.day.id))
                return "day actions are not ready";
            if (booth.introRevealTextEnt?.visible != false)
                return "intro reveal is visible";
            if (GiveBackActionManager.IsAwaitingNextTraveler)
                return "waiting for the next traveller";
            // Keep Match discrepancy registered during its own automatic
            // comparison so a newer request can replace the older one.
            return null;
        }

        internal static void Suspend()
        {
            Unregister("action suspension");
        }

        private static void UnregisterDiscrepancy(string reason = null)
        {
            var actions = registeredActions
                .Where(action => action is CheckDiscrepancyAction).ToArray();
            if (actions.Length > 0 && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(actions);
            registeredActions.RemoveAll(action => action is CheckDiscrepancyAction);
            registeredSignature = null;
            registeredTravelerPointer = IntPtr.Zero;
            discrepancyRefreshPending = false;
            if (actions.Length > 0 && !string.IsNullOrWhiteSpace(reason))
                Plugin.Log.LogInfo(
                    $"Unregistered player action 'match_discrepancy': {reason}.");
        }

        private static void Unregister(string reason = null)
        {
            var actions = registeredActions.ToArray();
            if (actions.Length > 0 && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(actions);
            if (actions.Length > 0 && !string.IsNullOrWhiteSpace(reason))
                Plugin.Log.LogInfo(
                    $"Unregistered player actions 'check_rules' and 'match_discrepancy': {reason}.");
            registeredActions.Clear();
            registeredDayId = -1;
            registeredBoothPointer = IntPtr.Zero;
            registeredRulesPointer = IntPtr.Zero;
            registeredTravelerPointer = IntPtr.Zero;
            registeredSignature = null;
            discrepancyRefreshPending = false;
        }
    }

    /// <summary>
    /// Captures the native Bootstrap object so the game's own auto-inspection
    /// planner can be used without replacing it with a custom mouse router.
    /// </summary>
    internal static class InspectionNativeBridge
    {
        internal static Game::play.Bootstrap Bootstrap { get; private set; }
        internal static Game::test.auto.AutoEnv Env { get; private set; }
        internal static Game::test.auto.AutoInput Input { get; private set; }
        internal static bool Active { get; set; }

        internal static void Capture(Game::play.Bootstrap bootstrap)
        {
            if (bootstrap?.layout == null || bootstrap.Pointer == Bootstrap?.Pointer)
                return;
            Bootstrap = bootstrap;
            Env = null;
            Input = null;
        }

        internal static Game::test.auto.AutoEnv CreateEnv()
        {
            if (Bootstrap?.layout == null)
                return null;
            Env = new Game::test.auto.AutoEnv(Bootstrap, null);
            return Env;
        }

        internal static bool IsModActionBusy =>
            DocumentActionManager.IsDragInProgress || DocumentActionManager.IsInspectionBusy ||
            StampActionManager.IsBusy || GiveBackActionManager.IsBusy ||
            EzicDecoderActionManager.IsBusy;

        internal static bool Step(ref Game::app.ent.Input realInput)
        {
            if (!Active || IsModActionBusy)
                return false;

            if (Input == null)
            {
                var rect = realInput?.limitRect;
                if (rect == null)
                    return false;
                double oldDelta = Game::app.Clock.fixedFrameDelta;
                try
                {
                    Input = new Game::test.auto.AutoInput(rect);
                }
                finally
                {
                    Game::app.Clock.fixedFrameDelta = oldDelta;
                }

                // AutoInput uses the game's 20 Hz action clock. The game is
                // running at 60 Hz here, so slow the movement and lengthen the
                // button/cooldown frames just as the native auto-player does.
                const double scale = 3.0;
                Input.kDragPixelsPerFrame /= scale;
                Input.kSwipeFrameCount = (int)(Input.kSwipeFrameCount * scale);
                Input.kSwipeCooldownFrameCount = (int)(Input.kSwipeCooldownFrameCount * scale);
                Input.kDefaultButtonDownFrameCount = (int)(Input.kDefaultButtonDownFrameCount * scale);
                Input.kButtonUpFrameCount = (int)(Input.kButtonUpFrameCount * scale);
                Input.kDefaultCooldownFrameCount = (int)(Input.kDefaultCooldownFrameCount * scale);
            }

            realInput = Input.stepAndGetInput();
            return true;
        }

        internal static void Reset()
        {
            Active = false;
            Env = null;
            Input = null;
        }
    }

    [HarmonyPatch]
    internal static class InspectionBootstrapPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            return AccessTools.GetDeclaredMethods(typeof(Game::play.Bootstrap))
                .Where(method => !method.IsStatic && !method.IsSpecialName &&
                    !method.Name.StartsWith("__hx", StringComparison.Ordinal));
        }

        private static void Postfix(object __instance)
        {
            InspectionNativeBridge.Capture(__instance as Game::play.Bootstrap);
        }
    }

    [HarmonyPatch]
    internal static class InspectionGameInputPatch
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(AccessTools.TypeByName("Game"), "update");
        }

        private static void Prefix(ref Game::app.ent.Input __0)
        {
            InspectionNativeBridge.Step(ref __0);
        }
    }

    [HarmonyPatch(typeof(Game::test.auto.AutoEnv), "getRouteTabNode")]
    internal static class InspectionNoRoutePatch
    {
        private static bool Prefix(ref Game::data.Node __result)
        {
            __result = null;
            return false;
        }
    }
}
