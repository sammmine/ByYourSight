using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ByYourSight.InputSystem.Nlu
{
    public enum VoiceIntent
    {
        None = 0,
        IdentifyObject,   // "ini apa"
        DescribeScene,    // "ada apa saja"
        SaveObject,       // "simpan [label]"
        FindObject,       // "cari [benda]"
        NavigateTo,       // "antar ke [tujuan]"
        Repeat,           // "ulangi"
        Detail,           // "detail"
        Mute,             // "diam"
        Unmute,           // "lanjut"
        Cancel,           // "batal"
        Help,             // "bantuan"
        ListSaved,        // "daftar simpanan"
        ClearSaved,       // "hapus simpanan" (destructive -> always confirmed)
        Confirm,          // "ya"
        Deny              // "tidak"
    }

    public sealed class NluResult
    {
        public string Transcript = "";
        public string Normalized = "";
        public VoiceIntent Intent = VoiceIntent.None;
        /// <summary>Object / destination / label, resolved against the vocabulary when possible.</summary>
        public string Slot = "";
        /// <summary>True if <see cref="Slot"/> matched a known vocabulary entry.</summary>
        public bool SlotResolved;
        /// <summary>0..1. Exact trigger ~0.95, fuzzy (ASR typo) trigger lower.</summary>
        public float Confidence;
        /// <summary>Intent needs a slot but none was spoken ("cari" without an object).</summary>
        public bool MissingSlot;
        /// <summary>The phrase that triggered the intent (for logging / evaluation).</summary>
        public string MatchedTrigger = "";
        /// <summary>The command was negated ("jangan ...") and turned into Cancel.</summary>
        public bool Negated;

        /// <summary>
        /// Canonical command understood by VoiceAndGestureController.ProcessVoiceCommand,
        /// e.g. "cari botol minum", "antar ke pintu", "ini apa". Empty if not executable.
        /// </summary>
        public string CanonicalCommand
        {
            get
            {
                switch (Intent)
                {
                    case VoiceIntent.IdentifyObject: return "ini apa";
                    case VoiceIntent.DescribeScene: return "ada apa saja";
                    case VoiceIntent.SaveObject: return string.IsNullOrEmpty(Slot) ? "simpan objek" : "simpan " + Slot;
                    case VoiceIntent.FindObject: return string.IsNullOrEmpty(Slot) ? "" : "cari " + Slot;
                    case VoiceIntent.NavigateTo: return string.IsNullOrEmpty(Slot) ? "" : "antar ke " + Slot;
                    case VoiceIntent.Repeat: return "ulangi";
                    case VoiceIntent.Detail: return "detail";
                    case VoiceIntent.Mute: return "diam";
                    case VoiceIntent.Unmute: return "lanjut";
                    case VoiceIntent.Cancel: return "batal";
                    case VoiceIntent.Help: return "bantuan";
                    case VoiceIntent.ListSaved: return "daftar simpanan";
                    case VoiceIntent.ClearSaved: return "hapus simpanan";
                    default: return "";
                }
            }
        }

        public override string ToString()
        {
            return $"{Intent} slot=\"{Slot}\"{(SlotResolved ? "*" : "")} conf={Confidence:0.00}{(MissingSlot ? " MISSING_SLOT" : "")} trigger=\"{MatchedTrigger}\" norm=\"{Normalized}\"";
        }
    }

    /// <summary>
    /// Rule-based Indonesian (+ English) NLU for free-form voice transcripts (e.g. from Whisper).
    /// Deterministic, offline, sub-millisecond, and has no Unity dependency so it can be unit
    /// tested outside the editor (see Tools/NluTests).
    ///
    /// Pipeline: normalize -> strip politeness/filler words -> match intent trigger phrases
    /// (exact, then per-token fuzzy to tolerate ASR typos) -> extract slot -> resolve slot
    /// against the object/destination vocabulary (exact, synonym, fuzzy).
    /// </summary>
    public class IntentParser
    {
        private sealed class Rule
        {
            public VoiceIntent Intent;
            public string[] Triggers;
            public SlotMode Slot;
            /// <summary>Higher wins when several rules match with equal trigger length.</summary>
            public int Priority;
            /// <summary>Trigger must be the first content token ("ke dapur").</summary>
            public bool StartOnly;
        }

        private enum SlotMode { None, After, AfterOrBefore, Optional }

        private readonly List<Rule> _rules = new List<Rule>();
        private readonly Dictionary<string, string> _vocabulary = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>Minimum similarity (0..1) for a fuzzy token/slot match.</summary>
        public float FuzzyThreshold = 0.78f;

        public IntentParser()
        {
            BuildRules();
            foreach (KeyValuePair<string, string> kv in IntentLexicon.ObjectSynonyms)
                AddVocabulary(kv.Key, kv.Value);
        }

        /// <summary>
        /// Adds a spoken term (e.g. a saved label "kunci kamar" or a destination name) that
        /// slots can resolve to. <paramref name="canonical"/> defaults to the term itself.
        /// </summary>
        public void AddVocabulary(string term, string canonical = null)
        {
            string key = Normalize(term);
            if (key.Length == 0) return;
            if (_vocabulary.ContainsKey(key)) return; // never override built-in synonyms ("door" -> "pintu")
            string value = string.IsNullOrWhiteSpace(canonical) ? key : Normalize(canonical);
            _vocabulary[key] = value;
        }

        // =====================================================================================

        public NluResult Parse(string transcript)
        {
            NluResult r = new NluResult { Transcript = transcript ?? "" };
            string norm = Normalize(transcript);
            r.Normalized = norm;
            if (norm.Length == 0)
                return r;

            List<string> tokens = new List<string>(norm.Split(' '));

            // "tolong" alone means help; otherwise it is just politeness.
            if (tokens.Count == 1 && (tokens[0] == "tolong" || tokens[0] == "bantu"))
            {
                r.Intent = VoiceIntent.Help;
                r.Confidence = 0.9f;
                r.MatchedTrigger = tokens[0];
                return r;
            }

            List<string> content = StripFillers(tokens);
            if (content.Count == 0)
            {
                ApplyYesNo(r, norm);
                return r;
            }

            Match best = null;
            foreach (Rule rule in _rules)
            {
                foreach (string trigger in rule.Triggers)
                {
                    Match m = FindTrigger(content, trigger, rule);
                    if (m != null && IsBetter(m, best))
                        best = m;
                }
            }

            if (best == null)
            {
                ApplyYesNo(r, norm);
                if (r.Intent == VoiceIntent.None)
                    TryObjectOnly(r, content);
                return r;
            }

            // "jangan antar saya ke pintu", "saya tidak mau cari botol" -> the user does NOT want
            // the action. Treat as Cancel (harmless) instead of executing it.
            if (IsNegated(content, best.Start) && best.Rule.Intent != VoiceIntent.Cancel && best.Rule.Intent != VoiceIntent.Mute)
            {
                r.Intent = VoiceIntent.Cancel;
                r.MatchedTrigger = "negasi + " + best.Trigger;
                r.Confidence = 0.7f;
                r.Negated = true;
                return r;
            }

            r.Intent = best.Rule.Intent;
            r.MatchedTrigger = best.Trigger;
            r.Confidence = best.Score;

            if (best.Rule.Slot != SlotMode.None)
                FillSlot(r, content, best);

            return r;
        }

        private static bool IsNegated(List<string> content, int triggerStart)
        {
            for (int i = Math.Max(0, triggerStart - 2); i < triggerStart; i++)
                if (IntentLexicon.Negations.Contains(content[i]))
                    return true;
            return false;
        }

        /// <summary>
        /// Only an object was spoken ("botol minum?"): most likely the user is looking for it.
        /// Returned with low confidence so the dialog layer asks "Cari botol minum?" first.
        /// </summary>
        private void TryObjectOnly(NluResult r, List<string> content)
        {
            if (content.Count > 3) return;
            string phrase = string.Join(" ", content);
            if (_vocabulary.TryGetValue(phrase, out string canonical))
            {
                r.Intent = VoiceIntent.FindObject;
                r.Slot = canonical;
                r.SlotResolved = true;
                r.Confidence = 0.55f;
                r.MatchedTrigger = "(hanya nama benda)";
            }
        }

        private void ApplyYesNo(NluResult r, string norm)
        {
            bool? yesNo = ParseYesNo(norm);
            if (!yesNo.HasValue) return;
            r.Intent = yesNo.Value ? VoiceIntent.Confirm : VoiceIntent.Deny;
            r.Confidence = 0.9f;
            r.MatchedTrigger = yesNo.Value ? "ya" : "tidak";
        }

        /// <summary>
        /// Yes/no answer for a pending confirmation ("ya", "iya betul", "tidak", "bukan itu").
        /// Returns null when the utterance is neither (e.g. a brand new command).
        /// </summary>
        public bool? ParseYesNo(string transcript)
        {
            string norm = Normalize(transcript);
            if (norm.Length == 0) return null;
            string[] tokens = norm.Split(' ');
            if (tokens.Length > 4) return null;

            bool yes = false, no = false;
            foreach (string t in tokens)
            {
                if (Array.IndexOf(IntentLexicon.ConfirmTriggers, t) >= 0) yes = true;
                else if (Array.IndexOf(IntentLexicon.DenyTriggers, t) >= 0) no = true;
            }
            if (no) return false;   // "ya bukan" / "tidak" -> no (safer default)
            if (yes) return true;
            return null;
        }

        // =====================================================================================
        // Normalization
        // =====================================================================================

        public static string Normalize(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";

            string lower = text.ToLowerInvariant();
            // Remove diacritics (é -> e)
            string decomposed = lower.Normalize(NormalizationForm.FormD);
            StringBuilder sb = new StringBuilder(decomposed.Length);
            foreach (char c in decomposed)
            {
                UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
                if (cat == UnicodeCategory.NonSpacingMark) continue;
                if (char.IsLetterOrDigit(c)) sb.Append(c);
                else if (c == '\'') continue;            // what's -> whats
                else sb.Append(' ');                     // punctuation, hyphen ("botol-botol") -> space
            }

            string[] parts = sb.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            List<string> outTokens = new List<string>(parts.Length);
            foreach (string p in parts)
            {
                string t = p;
                if (IntentLexicon.TokenRewrites.TryGetValue(t, out string rw))
                    t = rw;
                if (t.Length > 0)
                    outTokens.AddRange(t.Split(' '));
            }
            string joined = " " + string.Join(" ", outTokens) + " ";
            foreach (string[] pr in IntentLexicon.PhraseRewrites)
                joined = joined.Replace(pr[0], pr[1]);
            return joined.Trim();
        }

        private static List<string> StripFillers(List<string> tokens)
        {
            List<string> result = new List<string>(tokens.Count);
            for (int i = 0; i < tokens.Count; i++)
            {
                string t = tokens[i];
                if (IntentLexicon.Fillers.Contains(t))
                    continue;
                result.Add(StripPossessive(t));
            }
            return result;
        }

        /// <summary>"botolku" -> "botol", "tasnya" -> "tas", "kuncimu" -> "kunci".</summary>
        private static string StripPossessive(string t)
        {
            if (IntentLexicon.KnownWordsEndingInSuffix.Contains(t))
                return t;
            if (t.Length > 5 && t.EndsWith("nya")) return t.Substring(0, t.Length - 3);
            if (t.Length > 4 && (t.EndsWith("ku") || t.EndsWith("mu"))) return t.Substring(0, t.Length - 2);
            return t;
        }

        // =====================================================================================
        // Intent matching
        // =====================================================================================

        private sealed class Match
        {
            public Rule Rule;
            public string Trigger;
            public int Start;      // token index in content
            public int Length;     // trigger token count
            public float Score;
        }

        private static bool IsBetter(Match m, Match best)
        {
            if (best == null) return true;
            // Prefer more trigger tokens ("berhenti bicara" over "berhenti"), then score, then priority.
            if (m.Length != best.Length) return m.Length > best.Length;
            if (Math.Abs(m.Score - best.Score) > 0.001f) return m.Score > best.Score;
            if (m.Rule.Priority != best.Rule.Priority) return m.Rule.Priority > best.Rule.Priority;
            return m.Start < best.Start;
        }

        private Match FindTrigger(List<string> content, string trigger, Rule rule)
        {
            string[] tt = trigger.Split(' ');
            if (tt.Length > content.Count)
                return null;

            Match bestHere = null;
            int lastStart = rule.StartOnly ? 0 : content.Count - tt.Length;
            for (int start = 0; start <= lastStart; start++)
            {
                float score = 1f;
                bool ok = true;
                for (int k = 0; k < tt.Length; k++)
                {
                    string spoken = content[start + k];
                    if (spoken == tt[k]) continue;

                    // Fuzzy only for longer words: short words ("ini", "apa", "ke") must match exactly.
                    if (tt[k].Length >= 5 && spoken.Length >= 4)
                    {
                        float sim = Similarity(spoken, tt[k]);
                        if (sim >= FuzzyThreshold)
                        {
                            score = Math.Min(score, 0.55f + 0.4f * sim);
                            continue;
                        }
                    }
                    ok = false;
                    break;
                }
                if (!ok) continue;

                // Exact whole-utterance match is the strongest signal.
                float s = score >= 1f ? (tt.Length == content.Count ? 0.97f : 0.92f) : score;

                // Slot-less intents spoken inside a long sentence are less certain.
                if (rule.Slot == SlotMode.None && content.Count - tt.Length >= 3)
                    s -= 0.15f;

                Match m = new Match { Rule = rule, Trigger = trigger, Start = start, Length = tt.Length, Score = s };
                if (bestHere == null || m.Score > bestHere.Score)
                    bestHere = m;
            }
            return bestHere;
        }

        // =====================================================================================
        // Slot extraction & resolution
        // =====================================================================================

        private void FillSlot(NluResult r, List<string> content, Match m)
        {
            List<string> after = Slice(content, m.Start + m.Length, content.Count);
            List<string> before = Slice(content, 0, m.Start);

            List<string> phrase = CleanSlot(after);
            if (phrase.Count == 0 && m.Rule.Slot == SlotMode.AfterOrBefore)
                phrase = CleanSlot(before); // "botol saya di mana"

            if (phrase.Count == 0)
            {
                r.MissingSlot = m.Rule.Slot != SlotMode.Optional;
                return;
            }

            string raw = string.Join(" ", phrase);

            // A label the user is *creating* is kept verbatim ("obat jantung", "kunci kamar"),
            // unless the whole phrase is a known term ("water bottle" -> "botol minum").
            if (m.Rule.Intent == VoiceIntent.SaveObject)
            {
                if (TryResolve(phrase, out string whole, out float wsim, wholePhraseOnly: true))
                {
                    r.Slot = whole;
                    r.SlotResolved = true;
                }
                else
                {
                    r.Slot = raw;
                }
                return;
            }

            if (TryResolve(phrase, out string canonical, out float sim))
            {
                r.Slot = canonical;
                r.SlotResolved = true;
                if (sim < 1f) r.Confidence = Math.Min(r.Confidence, 0.5f + 0.4f * sim);
            }
            else
            {
                // Unknown word: keep it (a custom saved label like "obat jantung" is still valid).
                r.Slot = raw;
                if (m.Rule.Intent != VoiceIntent.SaveObject)
                    r.Confidence = Math.Min(r.Confidence, 0.8f);
            }
        }

        private static List<string> CleanSlot(List<string> tokens)
        {
            List<string> res = new List<string>(tokens);
            // "tempat ini sebagai dapur", "ini dengan nama obat" -> keep what follows the naming word.
            for (int i = res.Count - 1; i >= 0; i--)
            {
                if (IntentLexicon.SlotNamingWords.Contains(res[i]) && i < res.Count - 1)
                {
                    res = res.GetRange(i + 1, res.Count - i - 1);
                    break;
                }
            }
            // Leading connectors: "ke", "sebagai", "objek", "yang", ...
            while (res.Count > 0 && IntentLexicon.SlotLeadingNoise.Contains(res[0]))
                res.RemoveAt(0);
            // Trailing question words / locatives: "di mana", "ada", "sekarang", ...
            while (res.Count > 0 && IntentLexicon.SlotTrailingNoise.Contains(res[res.Count - 1]))
                res.RemoveAt(res.Count - 1);
            // Any remaining "di mana"/"dimana" span inside the slot ends it.
            int cut = res.IndexOf("dimana");
            if (cut >= 0) res = res.GetRange(0, cut);
            return res;
        }

        private bool TryResolve(List<string> phrase, out string canonical, out float similarity, bool wholePhraseOnly = false)
        {
            canonical = null;
            similarity = 0f;
            if (phrase.Count == 0) return false;

            if (wholePhraseOnly)
            {
                string whole = string.Join(" ", phrase);
                if (_vocabulary.TryGetValue(whole, out string exact))
                {
                    canonical = exact;
                    similarity = 1f;
                    return true;
                }
                foreach (KeyValuePair<string, string> kv in _vocabulary)
                {
                    float ws = Similarity(whole, kv.Key);
                    if (ws >= FuzzyThreshold && ws > similarity)
                    {
                        similarity = ws;
                        canonical = kv.Value;
                    }
                }
                return canonical != null;
            }

            // 1. Longest exact n-gram inside the phrase ("botol minum warna biru" -> "botol minum").
            for (int len = Math.Min(phrase.Count, 4); len >= 1; len--)
            {
                for (int s = 0; s + len <= phrase.Count; s++)
                {
                    string ngram = string.Join(" ", phrase.GetRange(s, len));
                    if (_vocabulary.TryGetValue(ngram, out string c))
                    {
                        canonical = c;
                        similarity = 1f;
                        return true;
                    }
                }
            }

            // 2. Fuzzy match of n-grams against the vocabulary (ASR spelling errors: "botl", "kurssi").
            string bestKey = null;
            float bestSim = 0f;
            for (int len = Math.Min(phrase.Count, 3); len >= 1; len--)
            {
                for (int s = 0; s + len <= phrase.Count; s++)
                {
                    string ngram = string.Join(" ", phrase.GetRange(s, len));
                    if (ngram.Length < 3) continue;
                    foreach (string key in _vocabulary.Keys)
                    {
                        if (key.Length < 3) continue;
                        float sim = Similarity(ngram, key);
                        if (sim > bestSim)
                        {
                            bestSim = sim;
                            bestKey = key;
                        }
                    }
                }
            }

            if (bestKey != null && bestSim >= FuzzyThreshold)
            {
                canonical = _vocabulary[bestKey];
                similarity = bestSim;
                return true;
            }
            return false;
        }

        private static List<string> Slice(List<string> list, int from, int to)
        {
            if (from >= to) return new List<string>();
            return list.GetRange(from, to - from);
        }

        /// <summary>Normalized Levenshtein similarity in [0,1].</summary>
        public static float Similarity(string a, string b)
        {
            if (a == b) return 1f;
            int n = a.Length, m = b.Length;
            if (n == 0 || m == 0) return 0f;
            int[] prev = new int[m + 1];
            int[] cur = new int[m + 1];
            for (int j = 0; j <= m; j++) prev[j] = j;
            for (int i = 1; i <= n; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= m; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                int[] tmp = prev; prev = cur; cur = tmp;
            }
            return 1f - (float)prev[m] / Math.Max(n, m);
        }

        // =====================================================================================
        // Rules
        // =====================================================================================

        private void BuildRules()
        {
            Add(VoiceIntent.Mute, SlotMode.None, 5, IntentLexicon.MuteTriggers);
            Add(VoiceIntent.Unmute, SlotMode.None, 5, IntentLexicon.UnmuteTriggers);
            Add(VoiceIntent.Cancel, SlotMode.None, 4, IntentLexicon.CancelTriggers);
            Add(VoiceIntent.ClearSaved, SlotMode.None, 6, IntentLexicon.ClearSavedTriggers);
            Add(VoiceIntent.ListSaved, SlotMode.None, 6, IntentLexicon.ListSavedTriggers);
            Add(VoiceIntent.Repeat, SlotMode.None, 3, IntentLexicon.RepeatTriggers);
            Add(VoiceIntent.Detail, SlotMode.None, 3, IntentLexicon.DetailTriggers);
            Add(VoiceIntent.Help, SlotMode.None, 2, IntentLexicon.HelpTriggers);
            Add(VoiceIntent.IdentifyObject, SlotMode.None, 3, IntentLexicon.IdentifyTriggers);
            Add(VoiceIntent.DescribeScene, SlotMode.None, 3, IntentLexicon.DescribeTriggers);
            Add(VoiceIntent.NavigateTo, SlotMode.After, 5, IntentLexicon.NavigateTriggers);
            Add(VoiceIntent.NavigateTo, SlotMode.After, 0, IntentLexicon.NavigateStartOnlyTriggers, startOnly: true);
            Add(VoiceIntent.FindObject, SlotMode.AfterOrBefore, 4, IntentLexicon.FindTriggers);
            Add(VoiceIntent.FindObject, SlotMode.After, 0, IntentLexicon.FindStartOnlyTriggers, startOnly: true);
            Add(VoiceIntent.SaveObject, SlotMode.Optional, 4, IntentLexicon.SaveTriggers);
        }

        private void Add(VoiceIntent intent, SlotMode slot, int priority, string[] triggers, bool startOnly = false)
        {
            // Triggers go through the same normalization + filler stripping as the utterance,
            // otherwise "bawa saya ke" could never match the stripped "bawa ke".
            List<string> normalized = new List<string>(triggers.Length);
            foreach (string trig in triggers)
            {
                List<string> toks = StripFillers(new List<string>(Normalize(trig).Split(' ')));
                if (toks.Count == 0) continue;
                string t = string.Join(" ", toks);
                if (!normalized.Contains(t)) normalized.Add(t);
            }
            _rules.Add(new Rule { Intent = intent, Slot = slot, Priority = priority, Triggers = normalized.ToArray(), StartOnly = startOnly });
        }
    }
}
