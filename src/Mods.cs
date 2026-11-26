using System;
using System.Collections.Generic;
using System.Linq;

namespace GwentProbe
{
    // What happened to the cards of my deck during the match: moved by an effect (Imperial Marine, ...) or got a power change (Allgod, ...).
    // Per card id: the sources and what each of them did. Shown as a frame in the picker window and as split rows in the deck list.
    internal static class Mods
    {
        private class Src { public int Up; public int Down; public int Delta; }
        private static readonly Dictionary<int, Dictionary<string, Src>> map = new Dictionary<int, Dictionary<string, Src>>();
        private static readonly Dictionary<int, int> lastPower = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> edge = new Dictionary<int, int>();     // +1 put on top of the deck, -1 put on the bottom
        private static readonly HashSet<int> assimilated = new HashSet<int>();               // not in the starting deck, got into it later
        private static readonly Dictionary<int, int> returns = new Dictionary<int, int>();
        private static readonly HashSet<int> kings = new HashSet<int>(), pawns = new HashSet<int>();   // highest / lowest current power in my deck
        private static readonly Dictionary<int, Dictionary<string, int>> retSrc = new Dictionary<int, Dictionary<string, int>>();   // returns per card that put it back
        private static string extremesSig = "";   // how many times drawn and put back

        public static void Clear() { map.Clear(); lastPower.Clear(); edge.Clear(); assimilated.Clear(); returns.Clear(); retSrc.Clear(); kings.Clear(); pawns.Clear(); extremesSig = ""; }

        // "#54:Imperial Marine" -> "MARINE", otherwise the card name in capitals
        public static string Short(string causeName)
        {
            if (string.IsNullOrEmpty(causeName)) return "?";
            int i = causeName.IndexOf(':');
            string n = i >= 0 ? causeName.Substring(i + 1) : causeName;
            if (n.Contains("Imperial Marine")) return "MARINE";
            n = n.Trim().ToUpperInvariant();
            return n.Length > 18 ? n.Substring(0, 18) : n;
        }

        public static bool ShowAssim = true;   // Set menu: off = no assimilate tags anywhere
        public static int AssimilatedCount { get { return ShowAssim ? assimilated.Count : 0; } }
        public static bool IsAssimilated(int id) { return ShowAssim && assimilated.Contains(id); }

        public static void SetEdge(int id, int e) { if (e == 0) edge.Remove(id); else edge[id] = e; }
        public static void LeftDeck(int id) { edge.Remove(id); }
        public static void Assimilated(int id) { if (assimilated.Add(id)) Probe.Write("MOD " + Probe.CardName(id) + " ASSIMILATE (not in the starting deck)"); }
        public static void Returned(int id, string source)
        {
            int n; returns.TryGetValue(id, out n); returns[id] = n + 1;
            Dictionary<string, int> d; if (!retSrc.TryGetValue(id, out d)) { d = new Dictionary<string, int>(); retSrc[id] = d; }
            int k; d.TryGetValue(source, out k); d[source] = k + 1;
            Probe.Write("MOD " + Probe.CardName(id) + " returned to the deck " + (n + 1) + "x by " + source);
        }

        // dir: +1 the card was moved up (towards the top of the deck), -1 down, 0 no move
        public static void Add(int id, string source, int dir, int delta)
        {
            Dictionary<string, Src> d;
            if (!map.TryGetValue(id, out d)) { d = new Dictionary<string, Src>(); map[id] = d; }
            Src s;
            if (!d.TryGetValue(source, out s)) { s = new Src(); d[source] = s; }
            if (dir > 0) s.Up++; else if (dir < 0) s.Down++;
            s.Delta += delta;
            if (s.Up == 0 && s.Down == 0 && s.Delta == 0) d.Remove(source);
            Probe.Write("MOD " + Probe.CardName(id) + " " + source + " dir " + dir + " power " + delta + " -> [" + Label(id) + "]");
        }

        private static string Arrows(int up, int down)
        {
            string t = "";
            if (up > 0) t += "\u2191" + (up > 1 ? up.ToString() : "");
            if (down > 0) t += (t.Length > 0 ? " " : "") + "\u2193" + (down > 1 ? down.ToString() : "");
            return t;
        }

        public class Line { public string Plain, Rich; }

        private static Line MakeLine(string text, string hex) { return new Line { Plain = text, Rich = "<color=#" + hex + ">" + text + "</color>" }; }

        // one coloured line per source, for the frame in the picker window: purple "ASSIMILATE", green "ALLGOD +2" (red when it is a debuff),
        // gold for a move only ("MARINE \u2191"), orange for a card that put it back into the deck ("TRAVELING MERCHANT +1 RETURN")
        public static List<Line> RichLines(int id, bool foreign = false)
        {
            var lines = new List<Line>();
            if (ShowAssim && (assimilated.Contains(id) || foreign)) lines.Add(MakeLine("ASSIMILATE", "C7ADFF"));
            Dictionary<string, Src> d;
            if (map.TryGetValue(id, out d))
                foreach (var kv in d)
                {
                    string s = kv.Key;
                    string ar = Arrows(kv.Value.Up, kv.Value.Down);
                    if (ar.Length > 0) s += " " + ar;
                    if (kv.Value.Delta != 0) s += " " + (kv.Value.Delta > 0 ? "+" : "") + kv.Value.Delta;
                    lines.Add(MakeLine(s, kv.Value.Delta > 0 ? "7CFF7C" : (kv.Value.Delta < 0 ? "FF6666" : "FFD13F")));
                }
            Dictionary<string, int> r;
            if (retSrc.TryGetValue(id, out r))
                foreach (var kv in r) lines.Add(MakeLine(kv.Key + " x" + kv.Value + " RETURN", "FF9926"));   // "+1 RETURN", then "x2 RETURN"
            return lines;
        }

        public static List<string> Lines(int id) { return RichLines(id).Select(l => l.Plain).ToList(); }

        public static string Label(int id) { return string.Join(" / ", Lines(id)); }

        // what the side list shows for a card (values only, no names): a power change, green arrow up = put on top of the deck,
        // red arrow down = put on the bottom, "assimilate" for a card that was not in the starting deck, the number of returns to the deck
        public class Info { public int Delta; public int Arrow; public bool Assim; public int Ret; public bool King, Pawn; public string Key = ""; }

        public static Info GetInfo(int id)
        {
            var i = new Info();
            Dictionary<string, Src> d;
            if (map.TryGetValue(id, out d)) i.Delta = d.Values.Sum(s => s.Delta);
            edge.TryGetValue(id, out i.Arrow);
            i.Assim = ShowAssim && assimilated.Contains(id);
            returns.TryGetValue(id, out i.Ret);
            i.King = kings.Contains(id); i.Pawn = pawns.Contains(id);
            i.Key = i.Delta + "|" + i.Arrow + "|" + i.Assim + "|" + i.Ret + "|" + i.King + "|" + i.Pawn;
            if (i.Delta == 0 && i.Arrow == 0 && !i.Assim && i.Ret == 0 && !i.King && !i.Pawn) i.Key = "";
            return i;
        }

        // the units of my deck with the highest ("king") and the lowest ("pawn") CURRENT power: base power at the start, buffs move it.
        // Nothing is marked when all of them have the same power.
        public static void UpdateExtremes(HashSet<int> inDeck, Func<int, bool> isUnit)
        {
            var ids = inDeck.Where(id => lastPower.ContainsKey(id) && isUnit(id)).ToList();
            var k = new List<int>(); var p = new List<int>();
            if (ids.Count >= 2)
            {
                int max = ids.Max(id => lastPower[id]), min = ids.Min(id => lastPower[id]);
                if (max != min)
                {
                    k = ids.Where(id => lastPower[id] == max).ToList();
                    p = ids.Where(id => lastPower[id] == min).ToList();
                }
            }
            string sig = string.Join(",", k.OrderBy(x => x)) + "/" + string.Join(",", p.OrderBy(x => x));
            if (sig == extremesSig) return;
            extremesSig = sig;
            kings.Clear(); foreach (var id in k) kings.Add(id);
            pawns.Clear(); foreach (var id in p) pawns.Add(id);
            Probe.Write("MOD king " + string.Join(" ", k.Select(Probe.CardName)) + " | pawn " + string.Join(" ", p.Select(Probe.CardName)));
        }

        // every snapshot, for the cards of my deck: a change of the card's current power is a buff / debuff from the latest effect
        public static void TrackPower(int id, int current, string source)
        {
            int last;
            if (!lastPower.TryGetValue(id, out last)) { lastPower[id] = current; return; }
            if (current == last) return;
            lastPower[id] = current;
            Add(id, source, 0, current - last);
        }

        // cards that left the deck are measured again from scratch when they come back
        public static void ForgetPowerExcept(HashSet<int> inDeck)
        {
            foreach (var id in lastPower.Keys.Where(k => !inDeck.Contains(k)).ToList()) lastPower.Remove(id);
        }
    }
}
