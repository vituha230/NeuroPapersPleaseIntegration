extern alias Game;

using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using NeuroSdk.Messages.Outgoing;
using NeuroSdk.Websocket;

namespace PapersPleaseIntegration.Patches
{
    internal static class NeuroContext
    {
        public static void Intro(Game::play.screen.Intro intro)
        {
            Send(null, intro.textField?.label?.text, false);
        }

        public static void Confirmation(Game::play.screen.Confirm confirm)
        {
            Send("Confirmation", confirm.messageTextField?.text, false);
        }

        public static void Support(string text, bool silent = true)
        {
            Send(null, text, false, silent);
        }

        public static string GetClockText(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
                return null;

            var console = booth.consoleEnt;
            var env = booth.get_boothEnv();
            double nowDate = env?.get_nowDate() ?? double.NaN;
            double hour = console?.get_hour() ?? double.NaN;
            double consoleDate = console?.date ?? double.NaN;
            string dateText = console?.dateTextField?.text;
            string time = FormatClockHour(hour);

            if (time == null && !double.IsNaN(nowDate))
            {
                var date = Game::Date.fromTime(nowDate);
                time = $"{date.getHours():00}:{date.getMinutes():00}";
            }

            if (string.IsNullOrWhiteSpace(dateText) && !double.IsNaN(nowDate))
                dateText = FormatClockDate(Game::Date.fromTime(nowDate));

            Plugin.Log.LogInfo($"Check clock: nowDate={nowDate}; consoleHour={hour}; consoleDate={consoleDate}; dateText={dateText}; time={time}");

            if (time == null && string.IsNullOrWhiteSpace(dateText))
                return null;

            return $"Time: {time ?? "unavailable"}\nDate: {dateText ?? "unavailable"}";
        }

        public static string GetWeightAndHeightText(Game::play.day.booth.Booth booth)
        {
            var traveler = booth?.engine?.env?.traveler ?? booth?.travelerEnt?.traveler;
            if (traveler == null)
                return null;

            int weight = traveler.weight;
            int height = traveler.get_heightInCm();
            Plugin.Log.LogInfo($"Check weight and height: native traveller weight={weight}kg; height={height}cm");
            return $"Weight: {weight}kg\nHeight: {height}cm";
        }

        private static string FormatClockHour(double hour)
        {
            if (double.IsNaN(hour) || double.IsInfinity(hour))
                return null;

            double normalized = hour % 24;
            if (normalized < 0)
                normalized += 24;

            int hours = (int)Math.Floor(normalized);
            int minutes = (int)Math.Round((normalized - hours) * 60,
                MidpointRounding.AwayFromZero);
            if (minutes == 60)
            {
                hours = (hours + 1) % 24;
                minutes = 0;
            }

            return $"{hours:00}:{minutes:00}";
        }

        private static string FormatClockDate(Game::Date date)
        {
            if (date == null)
                return null;

            string[] months =
            {
                "January", "February", "March", "April", "May", "June",
                "July", "August", "September", "October", "November", "December"
            };
            int month = date.getMonth();
            string monthName = month >= 0 && month < months.Length
                ? months[month]
                : month.ToString();
            return $"{monthName} {date.getDate()}, {date.getFullYear()}";
        }

        // BrothelHelp is an image-backed paper. Its prose is therefore not
        // available through FactSet. This is the text from the supplied note
        // image, used only when the native document has no readable fields.
        private const string BrothelHelpImageText =
            "A man named Dari Ludum promised me and my sister good work in Arstotzka.\n\n" +
            "I do not trust him. I am afraid he will take my passport and force me to work at brothel. He is in line today.\n\n" +
            "Please do something.";

        public static void Document(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (EzicDecoderActionManager.IsEzicDecoderPaper(paper))
            {
                Support(EzicDecoderActionManager.InspectContext, false);
                return;
            }

            if (EzicCodeKeyActionManager.IsEzicCodeKeyPaper(paper))
            {
                Support("Ezic Code Key", false);
                return;
            }

            if (EzicActionManager.IsEzicGridPaper(paper))
            {
                Support("Looks like some kind of code...", false);
                return;
            }

            if (EzicActionManager.IsEzicCardPaper(paper))
            {
                string ezicContext = EzicActionManager.GetInspectionContext(paper);
                if (!string.IsNullOrWhiteSpace(ezicContext))
                {
                    Support(ezicContext, false);
                    return;
                }
            }

            if (EzicActionManager.IsEzicNotePaper(paper))
            {
                if (!EzicActionManager.IsEzicNoteBackSide(paper))
                {
                    Support(EzicActionManager.GetFrontContext(), false);
                    return;
                }

                string noteMessage = GetEzicNoteMessage(booth, paper);
                if (!string.IsNullOrWhiteSpace(noteMessage))
                {
                    Support(noteMessage, false);
                    return;
                }
            }

            var env = paper.boothEnv ?? booth.engine?.env;
            bool isBrothelHelp = string.Equals(paper?.def?.id, "BrothelHelp",
                StringComparison.OrdinalIgnoreCase);
            bool isFingerprints = string.Equals(paper?.def?.id, "Fingerprints",
                StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paper?.def?.id, "Fingerprint",
                StringComparison.OrdinalIgnoreCase);
            if (env?.facts == null || string.IsNullOrEmpty(paper.def?.id))
            {
                if (isBrothelHelp)
                {
                    Plugin.Log.LogInfo("Inspect BrothelHelp: sending image-backed note text.");
                    Send("note", BrothelHelpImageText);
                }
                else
                {
                    string investigatorName = InvestigatorActionManager.FriendlyItemName(paper.def?.id);
                    if (!string.IsNullOrWhiteSpace(investigatorName))
                        Support(investigatorName, false);
                }
                return;
            }

            string prefix = paper.def.id + "/";
            var paths = new List<string>();
            try
            {
                var inspectables = booth.getAllVisibleInspectables(null);
                if (inspectables != null)
                {
                    for (int i = 0; i < inspectables.length; i++)
                    {
                        var inspectable = ((Il2CppObjectBase)inspectables[i]).Cast<Game::play.day.booth.Inspectable>();
                        string path = inspectable.factPath;
                        if (path?.StartsWith(prefix, StringComparison.Ordinal) == true &&
                            path.Length > prefix.Length && inspectable.selectable)
                            paths.Add(path);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Document visible-field trace failed: {ex.Message}");
            }

            // Before the inspection overlay opens, the game does not expose its
            // inner inspectables. In that case, use the document's own facts and
            // omit the internal visibility facts.
            if (paths.Count == 0)
            {
                var map = env.facts.facts;
                if (map?._keys != null && map.vals != null)
                {
                    for (int i = 0; i < map._keys.Length && i < map.vals.Length; i++)
                    {
                        string path = map._keys[i];
                        if (path?.StartsWith(prefix, StringComparison.Ordinal) != true ||
                            path.Length <= prefix.Length)
                            continue;

                        string field = path.Substring(prefix.Length);
                        if (field == "Visible" || field == "Exists" || field.Contains("/"))
                            continue;
                        paths.Add(path);
                    }
                }
            }

            bool isPassport = string.Equals(paper.def.id, "Passport", StringComparison.OrdinalIgnoreCase);
            bool isPezpert = string.Equals(paper.def.id, "Pezpert", StringComparison.OrdinalIgnoreCase);
            bool isIdSupplement = string.Equals(paper.def.id, "IdSupplement", StringComparison.OrdinalIgnoreCase);
            var parts = new List<string>();
            foreach (string path in paths)
            {
                var value = env.facts.getValue(path);
                // Use the native fact localization where available. The
                // EntryTicket/UseDate value is only a date; its "VALID ON"
                // label is part of the ticket image, so FriendlyField supplies it.
                string text = env.facts.getValueLocalizedText(path, value?.text);
                if (string.IsNullOrWhiteSpace(text))
                    text = value?.localizedText;
                if (string.IsNullOrWhiteSpace(text))
                    text = value?.text;
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                string field = path.Substring(prefix.Length);
                if (isPassport && string.Equals(field, "Face", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(text.Trim(), "VALID", StringComparison.OrdinalIgnoreCase))
                    text = "DOESNT MATCH";
                if (isFingerprints &&
                    (string.Equals(field, "Fingerprints", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(field, "Fingerprint", StringComparison.OrdinalIgnoreCase)) &&
                    IsFingerprintMismatch(booth, paper, text))
                    text = "DOESNT MATCH";
                if (isIdSupplement && string.Equals(field, "Description", StringComparison.OrdinalIgnoreCase))
                {
                    string hint = GetIdSupplementDescriptionHint(env, path, text);
                    if (!string.IsNullOrWhiteSpace(hint))
                        text = $"{text} ({hint})";
                }
                parts.Add($"{FriendlyField(field)}: {text}");
            }

            if (isPezpert)
                parts.Add("Looks like entire passport was drawn by hand on a piece of paper");

            if (isPassport)
            {
                string country = paper.def?.nation;
                if (string.IsNullOrWhiteSpace(country))
                    country = env?.traveler?.nationality;
                if (string.IsNullOrWhiteSpace(country))
                    country = booth.travelerEnt?.traveler?.nationality;
                if (!string.IsNullOrWhiteSpace(country))
                    parts.Insert(0, $"Country: {country}");
            }

            if (parts.Count == 0 && isBrothelHelp)
            {
                parts.Add(BrothelHelpImageText);
                Plugin.Log.LogInfo("Inspect BrothelHelp: no native text facts; sending image-backed note text.");
            }

            if (parts.Count == 0 && InvestigatorActionManager.IsPoliceItem(paper))
                parts.Add(InvestigatorActionManager.FriendlyItemName(paper.def?.id));

            if (parts.Count > 0)
            {
                string category = isBrothelHelp ? "note" : paper.def.id;
                string investigatorName = InvestigatorActionManager.FriendlyItemName(paper.def?.id);
                if (!string.IsNullOrWhiteSpace(investigatorName))
                    category = investigatorName;
                Send(category, string.Join("\n", parts));
            }
        }

        private static string GetIdSupplementDescriptionHint(
            Game::play.day.BoothEnv env, string path, string documentText)
        {
            if (env == null)
                return null;

            try
            {
                // The native error system tracks invalid fact paths. In
                // particular, a wrong IdSupplement description is represented
                // here without requiring the player to compare face images.
                bool valid = env.isValid(path);
                string invalidPath = env.findInvalidFactPath(path);
                string travelerDescription = env.traveler?.getDescription();
                Plugin.Log.LogInfo(
                    $"IdSupplement description validity: path={path}; valid={valid}; " +
                    $"invalidPath={invalidPath}; travelerDescription={travelerDescription}");
                return valid ? "VALID" : "DOESNT MATCH";
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read native IdSupplement description validity: {ex.Message}");
            }

            // Fallback for an unavailable native validity API: compare the
            // document's localized trait with the traveller's native trait.
            try
            {
                string travelerDescription = env.traveler?.getDescription();
                if (!string.IsNullOrWhiteSpace(travelerDescription) &&
                    !string.IsNullOrWhiteSpace(documentText))
                {
                    bool matches = string.Equals(documentText.Trim(), travelerDescription.Trim(),
                        StringComparison.OrdinalIgnoreCase);
                    return matches ? "VALID" : "DOESNT MATCH";
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not compare IdSupplement description with traveller: {ex.Message}");
            }
            return null;
        }

        private static string GetEzicNoteMessage(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            try
            {
                var env = paper.boothEnv ?? booth.engine?.env;
                if (env?.facts == null)
                    return null;

                const string path = "EzicNote/Message";
                var value = env.facts.getValue(path);
                string text = env.facts.getValueLocalizedText(path, value?.text);
                if (string.IsNullOrWhiteSpace(text))
                    text = value?.localizedText;
                if (string.IsNullOrWhiteSpace(text))
                    text = value?.text;
                return text;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read Ezic Note contents: {ex.Message}");
                return null;
            }
        }

        private static bool IsFingerprintMismatch(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, string paperCode)
        {
            try
            {
                var traveler = paper.boothEnv?.traveler ?? booth.engine?.env?.traveler ??
                    booth.travelerEnt?.traveler;
                string travelerCode = traveler?.fingerprintCode?.toString();

                // Some booth setups do not expose the traveller code directly.
                // The identity record contains the same authoritative value.
                if (string.IsNullOrWhiteSpace(travelerCode))
                {
                    var recordValue = paper.boothEnv?.facts?.getValue("IdentityRecord/Fingerprints") ??
                        booth.engine?.env?.facts?.getValue("IdentityRecord/Fingerprints");
                    travelerCode = recordValue?.text;
                }

                if (string.IsNullOrWhiteSpace(paperCode) ||
                    string.IsNullOrWhiteSpace(travelerCode))
                    return false;

                string normalizedPaperCode = NormalizeFingerprintCode(paperCode);
                string normalizedTravelerCode = NormalizeFingerprintCode(travelerCode);
                if (normalizedPaperCode.Length == 0 || normalizedTravelerCode.Length == 0)
                    return false;

                bool mismatch = !string.Equals(normalizedPaperCode, normalizedTravelerCode,
                    StringComparison.Ordinal);
                if (mismatch)
                    Plugin.Log.LogInfo(
                        $"Inspect Fingerprints: paperCode='{paperCode}'; travelerCode='{travelerCode}'; mismatch=True.");
                return mismatch;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not compare fingerprint codes: {ex.Message}");
                return false;
            }
        }

        private static string NormalizeFingerprintCode(string value)
        {
            return System.Text.RegularExpressions.Regex.Replace(
                value, @"[^A-Za-z0-9]", string.Empty).ToUpperInvariant();
        }

        private static string FriendlyField(string field)
        {
            switch (field)
            {
                case "BirthDate":
                    return "Date of birth";
                case "ExpirationDate":
                    return "Expiration date";
                case "UseDate":
                    return "Valid on";
                case "IdNumber":
                    return "ID number";
                case "IssuingCity":
                    return "Issuing city";
                default:
                    return field;
            }
        }

        public static void Newspaper(Game::play.screen.NewsScreen screen)
        {
            var day = screen.day;
            if (day == null)
                return;

            var parts = new List<string>();
            Add(parts, day.title);

            // The walk-to-work screen has the newspaper articles. The official
            // bulletin is a separate, movable paper later in the day.
            if (day.news?.articles != null)
            {
                for (int i = 0; i < day.news.articles.length; i++)
                    AddValue(parts, day.news.articles[i]);
            }

            Send("Newspaper", string.Join("\n\n", parts));
        }

        public static void DayStart(Game::play.screen.DayScreen screen)
        {
            string date = screen.booth?.introRevealTextEnt?.label?.text;
            if (string.IsNullOrWhiteSpace(date) && screen.day != null)
                date = $"Day {screen.day.id}";

            Send("Day start", date);
        }

        public static void BulletinPage(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            var day = booth?.day;
            if (day == null || paper?.def?.pages == null)
                return;

            int pageIndex = paper.get_page();
            if (pageIndex < 0 || pageIndex >= paper.def.pages.length)
                return;

            var page = ((Il2CppObjectBase)paper.def.pages[pageIndex]).Cast<Game::data.Page>();
            var parts = new List<string>();
            AddImagePageText(parts, page);

            string date = booth.introRevealTextEnt?.label?.text;
            if (page.marks != null)
            {
                for (int i = 0; i < page.marks.length; i++)
                {
                    var mark = ((Il2CppObjectBase)page.marks[i]).Cast<Game::data.Mark>();
                    string text = mark.text;
                    if (string.IsNullOrWhiteSpace(text))
                        continue;

                    if (text == "$NowDate")
                    {
                        if (paper.autoGetSequentialPageIndex() != 0)
                            Add(parts, date);
                        continue;
                    }

                    if (text.StartsWith("$PageNumber", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    int noticeIndex = PlaceholderIndex(text, "$Notice");
                    if (noticeIndex >= 0)
                    {
                        if (day.bulletin != null && noticeIndex < day.bulletin.length)
                            AddValue(parts, day.bulletin[noticeIndex]);
                        continue;
                    }

                    int newsIndex = PlaceholderIndex(text, "$News");
                    if (newsIndex >= 0)
                    {
                        if (day.news?.articles != null && newsIndex < day.news.articles.length)
                            AddNewsName(parts, day.news.articles[newsIndex]);
                        continue;
                    }

                    // Actual prose marks are safe to send; unresolved fact
                    // placeholders and navigation images are not player prose.
                    if (!text.StartsWith("$", StringComparison.Ordinal))
                        Add(parts, text);
                }
            }

            int sequentialPage = paper.autoGetSequentialPageIndex();
            int sequentialCount = paper.nav?.autoGetSequentialPageCount() ?? paper.def.pages.length;
            Send($"Official bulletin page {sequentialPage + 1}/{sequentialCount}",
                string.Join("\n\n", parts));
        }

        public static string RulebookPageState(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (booth?.day == null || paper?.def?.pages == null)
                return null;

            int pageIndex = paper.get_page();
            if (pageIndex < 0 || pageIndex >= paper.def.pages.length)
                return null;

            var page = ((Il2CppObjectBase)paper.def.pages[pageIndex]).Cast<Game::data.Page>();
            string pageId = page.id;
            var parts = new List<string>();
            Add(parts, pageId == "home" ? "Rules book. Homepage" : FriendlyPageName(pageId));

            var facts = (paper.boothEnv ?? booth.engine?.env)?.facts;
            bool upgradeContent = false;
            if (page.marks != null)
            {
                for (int i = 0; i < page.marks.length; i++)
                {
                    var mark = ((Il2CppObjectBase)page.marks[i]).Cast<Game::data.Mark>();

                    // Links are navigation, not prose. On the documents index,
                    // their text is still a useful list of recognized documents.
                    if (!string.IsNullOrEmpty(mark.link))
                    {
                        if (pageId == "docs" && !string.IsNullOrWhiteSpace(mark.text) &&
                            mark.link != "home" && !mark.link.StartsWith("#", StringComparison.Ordinal))
                            Add(parts, mark.text);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(mark.text))
                    {
                        if (mark.text.StartsWith("$", StringComparison.Ordinal))
                        {
                            bool added = AddRulebookFact(parts, paper, facts,
                                mark.text.Substring(1));
                            if (pageId == "booth" &&
                                mark.text.StartsWith("$Upgrade", StringComparison.OrdinalIgnoreCase))
                                upgradeContent |= added;
                        }
                        else if (!string.Equals(mark.text, FriendlyPageName(pageId),
                            StringComparison.OrdinalIgnoreCase))
                        {
                            Add(parts, mark.text);
                        }
                    }

                    // Some rules and region illustrations are image-backed
                    // facts. Resolve them too, but never send a PNG filename as
                    // though it were player-readable prose.
                    if (!string.IsNullOrWhiteSpace(mark.imageName) &&
                        mark.imageName.StartsWith("$", StringComparison.Ordinal))
                    {
                        string factId = mark.imageName.Substring(1);
                        bool added = AddRulebookFact(parts, paper, facts, factId);
                        if (pageId == "booth" &&
                            factId.StartsWith("Upgrade", StringComparison.OrdinalIgnoreCase))
                            upgradeContent |= added;
                    }
                }
            }

            AddStaticRulebookContent(parts, pageId);
            if (pageId == "booth" && !upgradeContent)
                Add(parts, "No upgrades installed");

            return string.Join("\n\n", parts);
        }

        internal static string FriendlyPageName(string pageId)
        {
            switch (pageId)
            {
                case "home": return "Home";
                case "basic": return "Basic rules";
                case "map": return "Regional map";
                case "region-ob": return "Obristan";
                case "region-an": return "Antegria";
                case "region-re": return "Republia";
                case "region-un": return "United Federation";
                case "region-im": return "Impor";
                case "region-ko": return "Kolechia";
                case "region-ar": return "Arstotzka";
                case "booth": return "Booth Info";
                case "docs": return "Documents";
                case "idcard": return "Id Card";
                case "entrypermit": return "Entry Permit";
                case "idsupplement": return "Id Supplement";
                case "accesspermit": return "Access Permit";
                case "workpermit": return "Work Pass";
                case "diplomaticauth": return "Diplomatic Auth.";
                case "asylumgrant": return "Grant of Asylum";
                case "vaccinecert": return "Vaccine Cert.";
                case "confiscation": return "Confiscation";
                case "last": return "Last page";
                default: return pageId;
            }
        }

        private static bool AddRulebookFact(List<string> parts,
            Game::play.day.booth.Paper paper, Game::data.FactSet facts, string factId)
        {
            string text;
            try
            {
                // Paper's remapper turns Rule0/Rule1/... into the rules active
                // for this day. Passing the '$' would bypass that remapping.
                string remapped = paper.getRemappedFactId(factId);
                var value = facts?.getValue("Rules/" + remapped);
                text = value?.localizedText;
                if (string.IsNullOrWhiteSpace(text))
                    text = value?.text;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Rulebook fact {factId} could not be read: {ex.Message}");
                return false;
            }

            if (string.IsNullOrWhiteSpace(text))
                return false;

            if (text.IndexOf(".png", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.StartsWith("BLANK:", StringComparison.OrdinalIgnoreCase))
                return AddRulebookImageLabel(parts, factId);

            if (factId.EndsWith("IssuingCities", StringComparison.OrdinalIgnoreCase))
                Add(parts, "Issuing cities:");
            else if (factId.EndsWith("Districts", StringComparison.OrdinalIgnoreCase))
                Add(parts, "Districts:");

            Add(parts, text);
            return true;
        }

        private static bool AddRulebookImageLabel(List<string> parts, string factId)
        {
            switch (factId)
            {
                case "IssuingCity":
                    Add(parts, "Passport ISS. field must be valid");
                    return true;
                case "SealRequired":
                    Add(parts, "Document must have a seal");
                    return true;
                case "DiploAccess":
                    Add(parts, "Authorization must grant access to Arstotzka");
                    return true;
                case "SealsMoa":
                    Add(parts, "Valid Ministry of Admission seals");
                    return true;
                case "SealsMol":
                    Add(parts, "Valid Ministry of Labor seals");
                    return true;
            }

            if (factId.StartsWith("DiploSeals", StringComparison.OrdinalIgnoreCase))
            {
                Add(parts, "Diplomatic seals");
                return true;
            }
            if (factId.EndsWith("-Passport0", StringComparison.OrdinalIgnoreCase))
            {
                Add(parts, "Passport");
                return true;
            }

            string upgrade = null;
            switch (factId)
            {
                case "Upgrade0": upgrade = "Toggle inspect (Space)"; break;
                case "Upgrade1": upgrade = "Toggle stamp bar (Tab)"; break;
                case "Upgrade2": upgrade = "Rulebook shortcuts"; break;
                case "Upgrade3": upgrade = "Quick inspect (double-click)"; break;
                case "Upgrade4": upgrade = "Multitouch"; break;
            }
            if (upgrade != null)
            {
                Add(parts, upgrade);
                return true;
            }
            return false;
        }

        private static void AddStaticRulebookContent(List<string> parts, string pageId)
        {
            switch (pageId)
            {
                case "map":
                    Add(parts, "Choose a region to read its passport, issuing-city, and seal information.");
                    break;
                case "booth":
                    Add(parts, "Inspector's booth");
                    Add(parts, "Shutter\nCounter\nRule book\nAudio transcript\nBulletin\nTime & Date");
                    Add(parts, "Upgrades");
                    break;
                case "docs":
                    Add(parts, "Officially recognized documents");
                    break;
                case "idcard":
                    Add(parts, "Arstotzkan ID card\nIssued to all Arstotzkan citizens");
                    break;
                case "entrypermit":
                    Add(parts, "Entry permit\nValid seals");
                    break;
                case "idsupplement":
                    Add(parts, "Identity supplement\nIssued to all qualified foreigners\nFor verification of foreigner's physical appearance\nVerify thumbprint only when fingerprint record is available\nThis is a short-issue document - verify expiration carefully");
                    break;
                case "accesspermit":
                    Add(parts, "Access permit\nValid seals\nThis document replaces entry permit and identity supplement");
                    break;
                case "workpermit":
                    Add(parts, "Work pass\nIssued to all qualified foreign labor\nValid seals");
                    break;
                case "diplomaticauth":
                    Add(parts, "Diplomatic authorization\nValidate seal with country page");
                    break;
                case "asylumgrant":
                    Add(parts, "Grant of asylum\nValid seals\nAlways verify fingerprints");
                    break;
                case "vaccinecert":
                    Add(parts, "Vaccine certificate\nPolio vaccination required for all entrants\nNo exceptions");
                    break;
                case "confiscation":
                    Add(parts, "Passport confiscation\nDrop passport in confiscation drawer\nPassport must be confiscated before detaining");
                    break;
                case "last":
                    Add(parts, "Glory to Arstotzka.\nRules & Regulations for Inspectors\n1982-1983 Edition\nDo not distribute under severe penalty");
                    break;
            }
        }

        private static void AddImagePageText(List<string> parts, Game::data.Page page)
        {
            // These two pages are PNGs, so their prose cannot be read from marks.
            switch (page.id)
            {
                case "correlatetut":
                    Add(parts, "Highlight two pieces of discrepant information from INSPECT mode to enable interrogation.");
                    break;
                case "boothtut":
                    Add(parts, "Arstotzkan Ministry of Admission\nInspector's Booth\nShutter\nCounter\nRule Book\nAudio Transcript\nBulletin Storage\nTime & Date");
                    break;
                case "news":
                    Add(parts, "NEWS");
                    break;
            }
        }

        private static int PlaceholderIndex(string text, string prefix)
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
                return -1;
            return int.TryParse(text.Substring(prefix.Length), out int index) ? index : -1;
        }

        private static void AddNewsName(List<string> parts, object value)
        {
            if (value is Il2CppObjectBase il2cppObject)
            {
                try
                {
                    var article = il2cppObject.Cast<Game::data.NewsArticle>();
                    Add(parts, string.IsNullOrWhiteSpace(article.title) ? article.sub : article.title);
                    return;
                }
                catch (Exception)
                {
                    // Fall through for a plain string value.
                }
            }
            AddValue(parts, value);
        }

        private static void AddValue(List<string> parts, object value)
        {
            if (value == null)
                return;

            if (!(value is Il2CppObjectBase il2cppObject))
            {
                Add(parts, value.ToString());
                return;
            }

            try
            {
                var article = il2cppObject.Cast<Game::data.NewsArticle>();
                Add(parts, article.title);
                Add(parts, article.sub);
                Add(parts, article.get_textForBulletin());
                return;
            }
            catch (Exception)
            {
                // Plain bulletin strings do not cast to NewsArticle.
            }

            try
            {
                var text = new Il2CppSystem.String(il2cppObject.Pointer);
                string managedText = text;
                managedText = managedText.Replace("[PAGESNOTE]", string.Empty);
                Add(parts, managedText);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Neuro context: could not read newspaper entry: {ex.Message}");
                Add(parts, value.ToString());
            }
        }

        private static void Add(List<string> parts, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            text = text.Trim();
            if (!parts.Contains(text))
                parts.Add(text);
        }

        private static void Send(string category, string text, bool includeCategory = true,
            bool silent = true)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            Plugin.Log.LogInfo(includeCategory
                ? $"Neuro context ({category}): {text}"
                : $"Neuro context: {text}");

            var connection = WebsocketConnection.Instance;
            if (connection == null)
            {
                Plugin.Log.LogError("Neuro context could not be queued: websocket connection is unavailable.");
                return;
            }

            Context.Send(includeCategory ? $"{category}:\n{text}" : text, silent);
            if (!silent)
                PokeManager.OnNonSilentMessage();
            Plugin.Log.LogInfo($"Neuro context queued; pending messages: {connection.messageQueue.Count}.");
        }
    }
}
