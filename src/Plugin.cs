using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine;

namespace GwentProbe
{
    // Gwent Probe 0.4: 0.2 s polling, DECK/MOVE/HIST events in match.log and an in-game deck-order overlay (F9 toggles it)
    //  1. 20 s after the start: writes the members of a list of game types to <game>\BepInEx\GwentProbe\types_extra.txt
    //  2. during a match: once a second reads the cards of the match (CardManager.AllCards) and writes every change of the
    //     deck / hand / graveyard / reveal zones to <game>\BepInEx\GwentProbe\match.log
    [BepInPlugin("hu.decktracker.gwentprobe", "Gwent Probe", "0.12.38")]
    public class Plugin : BasePlugin
    {
        internal static string Dir;

        private static Type FindAnyType(string fullName)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { var t = a.GetType(fullName, false); if (t != null) return t; } catch (Exception) { }
            }
            return null;
        }

        public override void Load()
        {
            Dir = Path.Combine(Paths.BepInExRootPath, "GwentProbe");
            Directory.CreateDirectory(Dir);
            Probe.Init(Log);
            Probe.Write("=== GwentProbe 0.12.38 started");

            try
            {
                // No class injection (it crashes on Unity 2022.3.62f2): a Harmony postfix on per-frame game methods gives the main-thread
                // callback, and the overlay is built of built-in uGUI components (see Ui.cs).
                var harmony = new Harmony("hu.decktracker.gwentprobe");
                var post = new HarmonyMethod(typeof(FrameHook).GetMethod("Postfix", BindingFlags.Static | BindingFlags.Public));
                int hooks = 0;
                foreach (var name in new[] { "UnityEngine.EventSystems.EventSystem", "GwentVisuals.BattleHandler" })
                {
                    var type = FindAnyType(name);
                    if (type == null) { Log.LogWarning("hook type not found: " + name); continue; }
                    var m = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                                .FirstOrDefault(x => x.Name == "Update" && x.GetParameters().Length == 0);
                    if (m == null) { Log.LogWarning("hook method not found: " + name + ".Update"); continue; }
                    harmony.Patch(m, postfix: post);
                    hooks++;
                    Log.LogInfo("hooked " + name + ".Update");
                }
                if (hooks == 0) Log.LogError("No per-frame hook could be installed: the tracker will not run");
                else Log.LogInfo("Gwent Probe 0.12.38 loaded");
            }
            catch (Exception ex)
            {
                Log.LogError("Installing the frame hook failed: " + ex);
            }

            if (!Probe.DebugLog) return;   // the type dump is a developer tool: only with "debuglog 1" in overlay.cfg
            var thread = new Thread(() =>
            {
                Thread.Sleep(20000);
                try { TypeDump.Run(); }
                catch (Exception ex) { Log.LogError("TypeDump failed: " + ex); }
            }) { IsBackground = true, Name = "GwentProbe-dump" };
            thread.Start();
        }
    }

    // Runs on Unity's main thread (the game objects must only be touched there), once per frame.
    public static class FrameHook
    {
        private static float next;
        private static float nextArt;
        private static int lastFrame = -1;

        public static void Postfix()
        {
            int frame = Time.frameCount;
            if (frame == lastFrame) return;   // two hooked methods: only the first one of a frame runs the tracker
            lastFrame = frame;
            Update();
            try { Ui.Begin(); }
            catch (Exception ex) { Probe.Error(ex); }
            try { Overlay.Draw(); }
            catch (Exception ex) { Probe.Error(ex); }
            try { ProvTracker.Draw(); }
            catch (Exception ex) { Probe.Error(ex); }
            try { MatchHud.Draw(); }
            catch (Exception ex) { Probe.Error(ex); }
            try { BoardPower.Draw(); BoardPower.DrawHand(); }
            catch (Exception ex) { Probe.Error(ex); }
            try { PickerDiag.Draw(); }
            catch (Exception ex) { Probe.Error(ex); }
            try { Ui.End(); }
            catch (Exception ex) { Probe.Error(ex); }
        }

        private static void Update()
        {
            try { if (Input.GetKeyDown(KeyCode.F9)) Overlay.Visible = !Overlay.Visible; }
            catch (Exception) { }
            try { BoardPower.Show = Overlay.AlwaysBase || Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt); }   // numbers while Alt is held, or always (settings)
            catch (Exception ex) { Probe.Error(ex); }
            try { if (Overlay.DeckSize == 0) DeckNames.Scan(); }   // in the menus: learn the names of my decks
            catch (Exception ex) { Probe.Error(ex); }
            try { BoardPower.Refresh(); }
            catch (Exception ex) { Probe.Error(ex); }
            try { if (Probe.DebugLog && Input.GetKeyDown(KeyCode.F10)) TextureScan.Run(); }
            catch (Exception ex) { Probe.Error(ex); }
            try { PickerDiag.Tick(); }   // the buttons of the "choose a card" window (marks + diagnostics)
            catch (Exception ex) { Probe.Error(ex); }

            float now = Time.realtimeSinceStartup;
            if (now > nextArt)
            {
                nextArt = now + 3f;
                try { Overlay.RefreshTextures(); } catch (Exception ex) { Probe.Error(ex); }
            }
            if (now < next) return;
            next = now + 0.2f;
            try
            {
                if (!Probe.Tick()) next = now + 2f; // no match: look less often
            }
            catch (Exception ex)
            {
                Probe.Error(ex);
            }
        }

    }

    // the names of my decks: the game keeps them in the main menu (deck selector); learned there, matched by the card list
    internal static class DeckNames
    {
        private static Dictionary<string, string> known = new Dictionary<string, string>();
        private static bool loaded, firstLogged, noMethodLogged;
        private static float next;
        private static int logs, diag;

        private static string FilePath { get { return Path.Combine(Plugin.Dir, "decknames.txt"); } }
        public static int Count { get { Load(); return known.Count; } }

        private static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int i = line.IndexOf('|');
                    if (i > 0) known[line.Substring(0, i)] = line.Substring(i + 1);
                }
            }
            catch (Exception) { }
        }

        private static void Save()
        {
            try { File.WriteAllLines(FilePath, known.Select(kv => kv.Key + "|" + kv.Value).ToArray()); } catch (Exception) { }
        }

        public static bool TryGet(string sig, out string name) { Load(); return known.TryGetValue(sig, out name); }

        public static void Scan()
        {
            float now = Time.realtimeSinceStartup;
            if (now < next) return;
            next = now + 2f;
            Load();
            int a = 0, b = 0;
            try { foreach (var it in UnityEngine.Object.FindObjectsOfType<GwentUnity.MainMenu.DeckSelectorItem>()) { a++; Learn(Probe.Get(it, "m_deck")); } }
            catch (Exception ex) { if (logs++ < 5) Probe.Write("DECKS scan (selector items) failed: " + ex.GetType().Name + " " + ex.Message); }
            try { foreach (var it in UnityEngine.Object.FindObjectsOfType<GwentVisuals.UIDeckButtonControl>()) { b++; object d = Probe.Get(it, "Deck"); if (d == null && diag++ < 12) Probe.Write("DECKS deck button without Deck object"); Learn(d); } }
            catch (Exception ex) { if (logs++ < 5) Probe.Write("DECKS scan (deck buttons) failed: " + ex.GetType().Name + " " + ex.Message); }
            if (!firstLogged && a + b > 0) { firstLogged = true; Probe.Write("DECKS found " + a + " selector item(s), " + b + " deck button(s)"); }
        }

        private static List<object> ToList(object o)
        {
            var res = new List<object>();
            if (o == null) return res;
            var en = o as System.Collections.IEnumerable;
            if (en != null) { foreach (var x in en) res.Add(x); return res; }
            var t = o.GetType();
            var cnt = t.GetProperty("Count");
            var get = t.GetMethod("get_Item");
            if (cnt != null && get != null)
            {
                int n = Convert.ToInt32(cnt.GetValue(o, null));
                for (int i = 0; i < n; i++) res.Add(get.Invoke(o, new object[] { i }));
            }
            return res;
        }

        private static void Learn(object deck)
        {
            if (deck == null) return;
            try
            {
                object nameObj = Probe.Get(deck, "Name");
                string name = nameObj == null ? "" : nameObj.ToString();
                // unnamed decks and the presets are stored as a placeholder ("###4", "$(…)"): the game shows their localized name
                if (name.Length == 0 || name.StartsWith("###") || name.StartsWith("$("))
                {
                    object ln = Probe.Get(deck, "LocalizedName");
                    string loc = ln == null ? "" : ln.ToString();
                    if (diag++ < 20) Probe.Write("DECKS placeholder name '" + name + "' -> localized '" + loc + "'");
                    if (loc.Length > 0) name = loc;
                }
                if (diag++ < 12) Probe.Write("DECKS deck object " + deck.GetType().Name + " name '" + name + "' id " + Probe.Get(deck, "Id"));
                if (name.Length == 0) return;
                var method = deck.GetType().GetMethod("GetRawCardList", new[] { typeof(bool), typeof(bool) });
                if (method == null) { if (!noMethodLogged) { noMethodLogged = true; Probe.Write("DECKS: GetRawCardList not found on " + deck.GetType().FullName); } return; }
                object raw = method.Invoke(deck, new object[] { false, false });
                var list = ToList(raw);
                if (diag++ < 20) Probe.Write("DECKS '" + name + "' card list: " + (raw == null ? "null" : raw.GetType().FullName) + ", " + list.Count + " entries");
                var ids = new List<int>();
                foreach (var card in list)
                {
                    object def = Probe.Get(card, "Definition");
                    object tid = def == null ? null : Probe.Get(def, "TemplateId");
                    ids.Add(tid == null ? 0 : Convert.ToInt32(tid));
                }
                if (ids.Count < 25) { if (logs++ < 8) Probe.Write("DECKS '" + name + "' has " + ids.Count + " cards in the list, skipped"); return; }
                string sig = string.Join("-", ids.OrderBy(i => i).Select(i => i.ToString()).ToArray());
                string old;
                if (known.TryGetValue(sig, out old) && old == name) return;
                known[sig] = name;
                Save();
                Probe.Write("DECKS learned '" + name + "' (" + ids.Count + " cards) " + sig.Substring(0, Math.Min(40, sig.Length)));
            }
            catch (Exception ex) { if (logs++ < 8) Probe.Write("DECKS learn failed: " + ex.GetType().Name + " " + ex.Message); }
        }
    }

    // win rate per deck: a deck is identified by the template ids of its cards; results are kept in stats.txt
    internal static class DeckStats
    {
        private class Rec { public string Name = ""; public int Wins, Losses; public bool Auto; }
        private static Dictionary<string, Rec> recs = new Dictionary<string, Rec>();
        private static bool loaded;
        private static string sig = "";
        private static Rec cur;
        public static string Leader = "";
        public static int MyCrowns, OppCrowns;
        public static bool Active;

        public static string Name { get { return cur != null ? cur.Name : ""; } }

        public static string Summary()
        {
            if (cur == null) return "";
            int n = cur.Wins + cur.Losses;
            return n == 0 ? "no games yet" : Math.Round(100.0 * cur.Wins / n) + "%  " + cur.Wins + "W " + cur.Losses + "L";
        }

        private static string FilePath { get { return Path.Combine(Plugin.Dir, "stats.txt"); } }

        private static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    var p = line.Split('|');
                    int w, l;
                    if (p.Length >= 4 && int.TryParse(p[2], out w) && int.TryParse(p[3], out l)) recs[p[0]] = new Rec { Name = p[1], Wins = w, Losses = l, Auto = p.Length >= 5 && p[4] == "1" };
                }
            }
            catch (Exception ex) { Probe.Write("stats load failed: " + ex.Message); }
        }

        private static void Save()
        {
            try { File.WriteAllLines(FilePath, recs.Select(kv => kv.Key + "|" + kv.Value.Name.Replace("|", " ") + "|" + kv.Value.Wins + "|" + kv.Value.Losses + "|" + (kv.Value.Auto ? "1" : "0")).ToArray()); }
            catch (Exception ex) { Probe.Write("stats save failed: " + ex.Message); }
        }

        public static void Reset()
        {
            if (cur == null) return;
            cur.Wins = 0; cur.Losses = 0;
            if (sig.Length > 0) { recs[sig] = cur; Save(); }
            Probe.Write("STATS reset for '" + cur.Name + "'");
        }

        public static void SetName(string name)
        {
            if (cur == null) return;
            cur.Name = name;
            cur.Auto = false;   // typed by hand: the name from the game does not overwrite it
            if (sig.Length > 0) { recs[sig] = cur; Save(); }
        }

        public static void StartMatch(List<int> ids)
        {
            Load();
            MyCrowns = 0; OppCrowns = 0;
            Active = ids.Count >= 25;
            if (!Active) { sig = ""; cur = new Rec { Name = Leader }; return; }
            sig = string.Join("-", ids.Select(i => Overlay.Tmpl.ContainsKey(i) ? Overlay.Tmpl[i] : 0).OrderBy(i => i).Select(i => i.ToString()).ToArray());
            if (!recs.TryGetValue(sig, out cur)) { cur = new Rec { Name = Leader.Length > 0 ? Leader : "My deck" }; recs[sig] = cur; Save(); }
            string known;
            if (DeckNames.TryGet(sig, out known))
            {
                if (cur.Name != known && (cur.Auto || cur.Name.Length == 0 || cur.Name == Leader || cur.Name == "My deck")) { cur.Name = known; cur.Auto = true; Save(); }
            }
            else Probe.Write("STATS no deck name known for this card list (" + DeckNames.Count + " decks learned)");
            Probe.Write("STATS deck '" + cur.Name + "' " + cur.Wins + "W " + cur.Losses + "L");
        }

        // called when the match is over (or the plugin sees no match): two crowns win a match
        public static void EndMatch()
        {
            if (!Active) return;
            Active = false;
            string result = "unfinished";
            if (MyCrowns >= 2 && MyCrowns > OppCrowns) { cur.Wins++; result = "win"; }
            else if (OppCrowns >= 2 && OppCrowns > MyCrowns) { cur.Losses++; result = "loss"; }
            Probe.Write("STATS match over, crowns me " + MyCrowns + " opponent " + OppCrowns + " -> " + result);
            if (result != "unfinished") { recs[sig] = cur; Save(); }
        }
    }

    // Alt (held): the printed (base) power of every unit on the board, drawn as a small number in the corner of the card
    public static class BoardPower
    {
        public static bool Show;
        private static List<GwentUnity.CardBattleView> views = new List<GwentUnity.CardBattleView>();
        private static float nextFind;
        private static int logs;

        public static void Toggle()
        {
            Show = !Show;
            nextFind = 0f;
            Probe.Write("BOARD power numbers " + (Show ? "on" : "off"));
        }

        public static void Refresh()
        {
            if (!Show && Mods.AssimilatedCount == 0) return;   // the card views are also needed for the tags of the cards in my hand
            float now = Time.realtimeSinceStartup;
            if (now < nextFind) return;
            nextFind = now + 0.5f;
            var arr = UnityEngine.Object.FindObjectsOfType<GwentUnity.CardBattleView>();
            views.Clear();
            foreach (var v in arr) views.Add(v);
        }

        private static Camera FindCamera()
        {
            var cam = Camera.main;
            if (cam != null) return cam;
            Camera best = null;
            foreach (var c in Camera.allCameras)
                if (c != null && c.enabled && (best == null || c.depth > best.depth)) best = c;
            return best;
        }

        // the screen corners (Unity pixels, y up) of the front face of a card collider: top-left, top-right, bottom-left. The card is tilted in the
        // fan, so the box bounds are too big: the box corners themselves are projected (the face = the two longest axes of the box).
        private static bool CardQuad(Collider col, Camera cam, out Vector2 tl, out Vector2 tr, out Vector2 bl)
        {
            tl = tr = bl = Vector2.zero;
            var bc = col.TryCast<BoxCollider>();
            if (bc == null) return false;
            Vector3 size = bc.size, ctr = bc.center;
            float[] sz = { size.x, size.y, size.z };
            int[] ax = { 0, 1, 2 };
            Array.Sort(ax, (i, j) => sz[j].CompareTo(sz[i]));   // longest first: height, width, depth
            Vector3[] e = { Vector3.right, Vector3.up, Vector3.forward };
            var t = bc.transform;
            Func<float, float, Vector3> P = (sa, sb) => t.TransformPoint(ctr + e[ax[1]] * (sa * sz[ax[1]] / 2f) + e[ax[0]] * (sb * sz[ax[0]] / 2f));
            Func<Vector3, Vector3> S = w => cam.WorldToScreenPoint(w);
            var up = S(P(0f, 1f)); var dn = S(P(0f, -1f));
            float sb0 = up.y >= dn.y ? 1f : -1f;           // the side of the height axis that is up on the screen
            var lf = S(P(-1f, 0f)); var rt = S(P(1f, 0f));
            float sa0 = lf.x <= rt.x ? -1f : 1f;           // the side of the width axis that is left
            var a = S(P(sa0, sb0)); var b = S(P(-sa0, sb0)); var c = S(P(sa0, -sb0));
            if (a.z <= 0f || b.z <= 0f || c.z <= 0f) return false;
            tl = new Vector2(a.x, a.y); tr = new Vector2(b.x, b.y); bl = new Vector2(c.x, c.y);
            return true;
        }

        // "assimilate" on the cards of my hand that were not in the starting deck (at the left part of the card, which stays visible in the fan)
        public static void DrawHand()
        {
            if (Mods.AssimilatedCount == 0) return;
            var cam = FindCamera();
            if (cam == null) return;
            foreach (var v in views)
            {
                try
                {
                    object card = Probe.Get(v, "Card");
                    if (card == null) continue;
                    int id = Convert.ToInt32(Probe.Get(card, "Id"));
                    if (!Mods.IsAssimilated(id)) continue;
                    object loc = Probe.Get(Probe.Get(card, "Position"), "Location");
                    string where = loc == null ? "" : loc.ToString();
                    bool board = false;
                    if (where != "Hand") continue;   // only in my hand: on the board the tag is in the way
                    var col = v.Collider;
                    if (col == null) continue;
                    Vector2 tl, tr, bl;
                    if (!CardQuad(col, cam, out tl, out tr, out bl)) continue;
                    // a point at the left edge of the card, below its power diamond (the part of the card that the fan leaves visible)
                    Vector2 p = board ? tl + (bl - tl) * 0.04f + (tr - tl) * 0.04f : tl + (bl - tl) * 0.27f + (tr - tl) * 0.05f;   // board: top left corner
                    float cw = (tr - tl).magnitude, ch = (bl - tl).magnitude;
                    int size = (int)Math.Max(9f, Math.Min(22f, ch * (board ? 0.09f : 0.065f)));
                    var r = new Rect(p.x, Screen.height - p.y, Math.Min(cw * 0.6f, size * 6.2f), size * 1.5f);
                    Ui.Box(r, new Color(0.05f, 0.05f, 0.07f, 0.75f));
                    Ui.Label(r, "assimilate", new Color(0.78f, 0.68f, 1f), TextAnchor.MiddleCenter, size, true, true);
                }
                catch (Exception ex) { if (logs++ < 12) Probe.Write("HAND tag error: " + ex.GetType().Name + " " + ex.Message); }
            }
        }

        public static void Draw()
        {
            if (!Show) return;
            var cam = FindCamera();
            if (cam == null) { if (logs++ < 3) Probe.Write("BOARD no camera"); return; }
            int drawn = 0;
            foreach (var v in views)
            {
                try
                {
                    object card = Probe.Get(v, "Card");
                    if (card == null) continue;
                    int id = Convert.ToInt32(Probe.Get(card, "Id"));
                    object loc = Probe.Get(Probe.Get(card, "Position"), "Location");
                    string where = loc == null ? "" : loc.ToString();
                    if (where != "Melee" && where != "Ranged" && where != "Siege") continue;
                    int power;
                    if (!Overlay.Power.TryGetValue(id, out power)) continue;
                    bool spell;
                    if (Overlay.Spell.TryGetValue(id, out spell) && spell) continue;
                    var col = v.Collider;
                    if (col == null) continue;
                    var b = col.bounds;
                    float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                    bool ok = true;
                    for (int i = 0; i < 8 && ok; i++)
                    {
                        var corner = new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                        var sp = cam.WorldToScreenPoint(corner);
                        if (sp.z <= 0f) { ok = false; break; }
                        x0 = Math.Min(x0, sp.x); x1 = Math.Max(x1, sp.x); y0 = Math.Min(y0, sp.y); y1 = Math.Max(y1, sp.y);
                    }
                    if (!ok) continue;
                    float top = Screen.height - y1;   // IMGUI y goes down
                    float size = Math.Max(16f, Math.Min(46f, (y1 - y0) * 0.20f));
                    var r = new Rect(x0 + 3, Screen.height - y0 - size - 3, size * 1.1f, size);   // bottom left corner of the card
                    if (logs < 12) { logs++; Probe.Write("BOARD card #" + id + ":" + Overlay.Names[id] + " " + where + " power " + power + " screen x " + x0 + ".." + x1 + " y " + y0 + ".." + y1 + " cam " + cam.name); }
                    Ui.Box(r, new Color(0f, 0f, 0f, 0.55f));
                    Ui.Label(r, power.ToString(), Color.white, TextAnchor.MiddleCenter, (int)(size * 0.7f), true, false);
                    drawn++;
                }
                catch (Exception ex) { if (logs++ < 12) Probe.Write("BOARD draw error: " + ex.GetType().Name + " " + ex.Message); }
            }
            if (logs < 12 && drawn == 0) { logs++; Probe.Write("BOARD views found: " + views.Count + ", drawn 0"); }
        }
    }

    // The overlay: a deck list (by provision, cards fade as they are drawn) and what the player knows about the deck order.
    // Prob[card id][position] = how likely it is that the card is at that position, as far as the player can know:
    // a revealed order is 100 %, every card that is added or shuffled in at an unknown place lowers the odds.
    internal static class Overlay
    {
        private class Entry { public string Name; public int Prov; public int Art; public int Total; public int Power; public bool Spell; public bool Gold; public Mods.Info Info; public List<int> Ids = new List<int>(); }
        public static Dictionary<int, int> Power = new Dictionary<int, int>();      // card id -> base power
        public static Dictionary<int, bool> Spell = new Dictionary<int, bool>();    // card id -> not a unit (special / artifact / stratagem)
        public static Dictionary<int, bool> Gold = new Dictionary<int, bool>();     // card id -> gold or silver (only one copy possible)
        private static List<string> notes = new List<string>();
        private static Texture2D starTex;

        // a line in the "Changes" box: what happened to the deck order (revealed, sorted, card added, ...)
        public static void Note(string text)
        {
            if (notes.Count > 0 && notes[notes.Count - 1] == text) return;
            notes.Add(text);
            while (notes.Count > 5) notes.RemoveAt(0);
        }

        private static Entry MakeEntry(int id)
        {
            return new Entry
            {
                Name = Name(id), Prov = Prov.ContainsKey(id) ? Prov[id] : 0, Art = Art.ContainsKey(id) ? Art[id] : 0,
                Power = Power.ContainsKey(id) ? Power[id] : 0, Spell = Spell.ContainsKey(id) && Spell[id], Gold = Gold.ContainsKey(id) && Gold[id]
            };
        }

        // a small bronze star (the game shows it instead of the power number on spells)
        private static Texture2D Star()
        {
            if (starTex != null && Alive(starTex)) return starTex;
            const int n = 48;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false);
            var pts = new Vector2[10];
            for (int i = 0; i < 10; i++)
            {
                float ang = (float)(Math.PI / 2 + i * Math.PI / 5), r = (i % 2 == 0) ? 22f : 9f;
                pts[i] = new Vector2(24f + r * (float)Math.Cos(ang), 24f + r * (float)Math.Sin(ang));
            }
            var col = new Color(0.78f, 0.62f, 0.47f, 1f);
            var clear = new Color(0f, 0f, 0f, 0f);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    bool inside = false;
                    for (int i = 0, j = 9; i < 10; j = i++)
                        if (((pts[i].y > y) != (pts[j].y > y)) && (x < (pts[j].x - pts[i].x) * (y - pts[i].y) / (pts[j].y - pts[i].y) + pts[i].x)) inside = !inside;
                    t.SetPixel(x, y, inside ? col : clear);
                }
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            t.filterMode = FilterMode.Bilinear;
            starTex = t;
            return t;
        }

        public static bool Visible = true;
        public static Dictionary<int, double[]> Prob = new Dictionary<int, double[]>();
        public static List<int> DeckIds = new List<int>();     // cards in the deck now, top first
        public static int DeckSize;
        public static Dictionary<int, string> Names = new Dictionary<int, string>();
        public static Dictionary<int, int> Tmpl = new Dictionary<int, int>();   // card id -> template id
        public static Dictionary<int, int> Prov = new Dictionary<int, int>();   // card id -> provision
        public static Dictionary<int, int> Art = new Dictionary<int, int>();    // card id -> ArtId
        private static Dictionary<int, int> artW = new Dictionary<int, int>();   // ArtId -> width of the copied texture (128 or 256)
        private static Dictionary<int, Texture2D> art = new Dictionary<int, Texture2D>();  // ArtId -> loaded card art (128x256)
        private static int artTries;
        private static bool artLogged;
        private static bool drawLogged;
        private static Dictionary<int, IntPtr> pins = new Dictionary<int, IntPtr>();
        private static int drawFailures;
        private static Dictionary<int, Entry> list = new Dictionary<int, Entry>(); // template id -> entry (the deck list)
        public static int X = 20, Y = 120, FontSize = 17, MaxLines = 10;
        public static int W = 340, RowH = 38, Focus = 20;
        public static int OX = -1, OY = -1, OScale = 100;   // deck order window: position (-1 = next to the list) and size in %
        public static float Alpha = 1f;                     // opacity of the whole overlay (settings slider)
        public static bool AlwaysBase;                      // base power of the units on the board without holding Alt
        public static bool SettingsOpen, SettingsDirty;
        public static bool GoldBold, BronzeBold;          // bold text for gold / bronze cards in the deck list
        public static int GoldSize = 100, BronzeSize = 100, TagSize = 100, StatAlpha = 100;
        public static bool StatBold = true, StatAlways;   // status column: bold text, shown without holding Shift   // text size of gold / bronze cards in %
        private static Rect gear, resetBtn;
        private static float resetArmedUntil;
        private static int curSize = 16;       // text size and weight of Label / ShadowLabel
        private static bool curBold;
        public static bool OrderInfo;                       // a card has revealed / sorted / peeked the deck: only then the chances are shown   // list width, row height (both set by dragging the corner), portrait focus in % of the art height
        public const double MinShown = 0.10;

        public static void ResetList()
        {
            foreach (var kv in pins) { try { Il2CppInterop.Runtime.IL2CPP.il2cpp_gchandle_free(kv.Value); } catch (Exception) { } }
            pins.Clear();
            foreach (var t in art.Values) { try { UnityEngine.Object.Destroy(t); } catch (Exception) { } }
            list.Clear(); art.Clear(); artW.Clear(); Power.Clear(); Spell.Clear(); Gold.Clear(); notes.Clear(); OrderInfo = false; artTries = 0; artLogged = false; drawLogged = false; drawFailures = 0;
        }

        // the card art is a loaded 128x256 texture named "<ArtId><4 digits>", e.g. 23230000. The game's texture objects can disappear
        // (the managed wrappers of them were already dead right after the search), so every wanted picture is copied into a texture of our own.
        public static void RefreshTextures()
        {
            if (list.Count == 0 || artTries >= 40) return;
            var wanted = new HashSet<int>(list.Values.Select(e => e.Art));
            wanted.RemoveWhere(a => art.ContainsKey(a) && artW.ContainsKey(a) && artW[a] >= 256);   // look for the sharper 256x512 version until we have it   // a copy that fails to draw is removed in Draw and made again
            if (wanted.Count == 0) return;
            artTries++;
            var best = new Dictionary<int, Texture2D>();
            foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                try
                {
                    if (t == null) continue;
                    string n = t.name;
                    int artId;
                    if (n.Length != 8 || t.height != t.width * 2 || (t.width != 128 && t.width != 256) || !int.TryParse(n.Substring(0, 4), out artId) || !wanted.Contains(artId)) continue;
                    Texture2D cur;
                    if (best.TryGetValue(artId, out cur)) { if (cur.width > t.width) continue; if (cur.width == t.width && !n.EndsWith("0000")) continue; }
                    best[artId] = t;
                }
                catch (Exception) { }
            }
            foreach (var kv in best)
            {
                try
                {
                    var src = kv.Value;
                    int have;
                    if (artW.TryGetValue(kv.Key, out have) && have >= src.width) continue;
                    var rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32);
                    Graphics.Blit(src, rt);
                    var previous = RenderTexture.active;
                    RenderTexture.active = rt;
                    var copy = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false);
                    copy.ReadPixels(new Rect(0, 0, src.width, src.height), 0, 0);
                    copy.Apply();
                    RenderTexture.active = previous;
                    RenderTexture.ReleaseTemporary(rt);
                    copy.hideFlags = HideFlags.HideAndDontSave;
                    copy.filterMode = FilterMode.Bilinear;
                    copy.wrapMode = TextureWrapMode.Clamp;
                    Texture2D oldCopy;
                    if (art.TryGetValue(kv.Key, out oldCopy)) { try { UnityEngine.Object.Destroy(oldCopy); } catch (Exception) { } }
                    // the IL2CPP side of our texture was garbage collected right after the first frame: pin it with a strong GC handle
                    IntPtr handle = Il2CppInterop.Runtime.IL2CPP.il2cpp_gchandle_new(copy.Pointer, true);
                    IntPtr oldHandle;
                    if (pins.TryGetValue(kv.Key, out oldHandle)) { try { Il2CppInterop.Runtime.IL2CPP.il2cpp_gchandle_free(oldHandle); } catch (Exception) { } }
                    pins[kv.Key] = handle;
                    art[kv.Key] = copy;
                    artW[kv.Key] = src.width;
                    var px = copy.GetPixel(64, 190);
                    Probe.Write("ART copied " + kv.Key + " from " + src.name + " " + src.width + "x" + src.height + " " + src.format + " sample pixel r=" + px.r.ToString("0.00") + " g=" + px.g.ToString("0.00") + " b=" + px.b.ToString("0.00") + " a=" + px.a.ToString("0.00"));
                }
                catch (Exception ex) { Probe.Write("ART copy failed for " + kv.Key + ": " + ex.GetType().Name + " " + ex.Message); }
            }
            if (!artLogged && (artTries >= 3 || list.Values.All(e => art.ContainsKey(e.Art))))
            {
                artLogged = true;
                foreach (var e in list.Values) Probe.Write("ART " + e.Name + " artId=" + e.Art + " -> " + (art.ContainsKey(e.Art) ? "found" : "missing") + " (try " + artTries + ")");
            }
        }



        private static bool Alive(Texture2D t)
        {
            // (object) cast: the Unity "== null" operator said "destroyed" for our own copies, so look at the native pointer instead
            try { return (object)t != null && t.Pointer != IntPtr.Zero; } catch (Exception) { return false; }
        }

        // a card that was created into my deck during the match (Henry var Attre, ...) joins the deck list
        private static Texture2D arrowUpTex, arrowDownTex;

        // a block arrow (white, tinted when drawn): up = put on top of the deck, down = put on the bottom
        private static Texture2D ArrowTex(bool up)
        {
            var cached = up ? arrowUpTex : arrowDownTex;
            if (cached != null && Alive(cached)) return cached;
            const int n = 32;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false);
            var clear = new Color(0f, 0f, 0f, 0f);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int yy = up ? y : n - 1 - y;                       // draw an arrow pointing up, mirrored for down
                    bool head = yy >= 15 && yy <= 30 && Math.Abs(x - 15.5f) <= (30 - yy) * 0.95f + 0.5f;
                    bool stem = yy >= 2 && yy < 15 && x >= 11 && x <= 20;
                    t.SetPixel(x, y, head || stem ? Color.white : clear);
                }
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            t.filterMode = FilterMode.Bilinear;
            if (up) arrowUpTex = t; else arrowDownTex = t;
            return t;
        }

        // the status of one card, right of its row: power change, arrow (top / bottom of the deck), returns, assimilate; on a soft dark pill
        private static void DrawStatus(Mods.Info inf, float x0, float ry, float h, int fsz, bool inDeck)
        {
            if (inf == null || inf.Key.Length == 0) return;
            bool assim = inf.Assim && inDeck;   // in my hand the card itself shows it
            if (inf.Delta == 0 && inf.Arrow == 0 && inf.Ret == 0 && !inf.King && !inf.Pawn && !assim) return;
            float a = StatAlpha / 100f;
            int sz = Math.Max(8, (int)Math.Round(fsz * 0.9f * TagSize / 100f));
            float ph = Math.Min(h, sz * 1.7f), gap = sz * 0.45f, pad = sz * 0.5f;
            string dt = inf.Delta != 0 ? (inf.Delta > 0 ? "+" : "") + inf.Delta : "";
            string rt = inf.Ret > 0 ? inf.Ret.ToString() : "";
            int asm = Math.Max(8, (int)Math.Round(sz * 0.75f));
            float icon = sz * 1.15f;
            float wDelta = dt.Length > 0 ? sz * 0.62f * dt.Length + 2f : 0f;
            float wArrow = inf.Arrow != 0 ? icon : 0f;
            float wRank = inf.King || inf.Pawn ? icon : 0f;
            float wRet = inf.Ret > 0 ? icon + 2f + sz * 0.62f * rt.Length : 0f;
            float wAsm = assim ? asm * 0.55f * 10f : 0f;
            int parts = (wRank > 0f ? 1 : 0) + (dt.Length > 0 ? 1 : 0) + (inf.Arrow != 0 ? 1 : 0) + (inf.Ret > 0 ? 1 : 0) + (assim ? 1 : 0);
            float total = wRank + wDelta + wArrow + wRet + wAsm + gap * (parts - 1) + pad * 2f;
            float cy = ry + h / 2f;
            Ui.Box(new Rect(x0, cy - ph / 2f, total, ph), new Color(0.05f, 0.05f, 0.07f, 0.6f * a));
            bool wasBold = curBold; int wasSize = curSize;
            curBold = StatBold;
            float px = x0 + pad;
            if (wRank > 0f)   // king = highest power in the deck, pawn = lowest
            {
                Ui.Pic(new Rect(px, cy - icon / 2f, icon, icon), RankTex(inf.King), new Rect(0f, 0f, 1f, 1f), inf.King ? new Color(0.35f, 0.95f, 0.35f, a) : new Color(1f, 0.3f, 0.3f, a));
                px += wRank + gap;
            }
            if (dt.Length > 0)
            {
                curSize = sz;
                ShadowLabel(px, cy - h / 2f, wDelta, h, dt, inf.Delta > 0 ? new Color(0.45f, 1f, 0.45f, a) : new Color(1f, 0.4f, 0.4f, a), TextAnchor.MiddleLeft);
                px += wDelta + gap;
            }
            if (inf.Arrow != 0)
            {
                Ui.Pic(new Rect(px, cy - icon / 2f, icon, icon), ArrowTex(inf.Arrow > 0), new Rect(0f, 0f, 1f, 1f), inf.Arrow > 0 ? new Color(0.35f, 0.95f, 0.35f, a) : new Color(1f, 0.3f, 0.3f, a));
                px += wArrow + gap;
            }
            if (inf.Ret > 0)
            {
                curSize = sz;
                Ui.Pic(new Rect(px, cy - icon / 2f, icon, icon), Refresh(), new Rect(0f, 0f, 1f, 1f), new Color(1f, 0.6f, 0.15f, a));
                ShadowLabel(px + icon + 2f, cy - h / 2f, sz * 0.62f * rt.Length + 4f, h, rt, new Color(1f, 0.6f, 0.15f, a), TextAnchor.MiddleLeft);
                px += wRet + gap;
            }
            if (assim)
            {
                curSize = asm;
                ShadowLabel(px, cy - h / 2f, wAsm, h, "assimilate", new Color(0.78f, 0.68f, 1f, a), TextAnchor.MiddleLeft);
            }
            curBold = wasBold; curSize = wasSize;
        }

        private static Texture2D refreshTex;

        // a small "refresh" icon (a ring with an arrow head): a card that was drawn and put back into the deck
        private static Texture2D Refresh()
        {
            if (refreshTex != null && Alive(refreshTex)) return refreshTex;
            const int n = 48;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false);
            var col = Color.white;   // tinted orange when drawn
            var clear = new Color(0f, 0f, 0f, 0f);
            Vector2 a = P(65f, 22f), b = P(65f, 6f), c = P(12f, 14f);   // the arrow head at the end of the ring
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = x - 24f, dy = y - 24f, d = (float)Math.Sqrt(dx * dx + dy * dy);
                    float ang = (float)(Math.Atan2(dy, dx) * 180.0 / Math.PI);
                    if (ang < 0) ang += 360f;
                    bool inside = d >= 10f && d <= 16f && !(ang > 10f && ang < 65f);
                    if (!inside && InTri(new Vector2(x, y), a, b, c)) inside = true;
                    t.SetPixel(x, y, inside ? col : clear);
                }
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            t.filterMode = FilterMode.Bilinear;
            refreshTex = t;
            return t;
        }

        private static Vector2 P(float deg, float r) { float a = deg * (float)Math.PI / 180f; return new Vector2(24f + r * (float)Math.Cos(a), 24f + r * (float)Math.Sin(a)); }

        private static bool InTri(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = (p.x - b.x) * (a.y - b.y) - (a.x - b.x) * (p.y - b.y);
            float d2 = (p.x - c.x) * (b.y - c.y) - (b.x - c.x) * (p.y - c.y);
            float d3 = (p.x - a.x) * (c.y - a.y) - (c.x - a.x) * (p.y - a.y);
            bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
            return !(neg && pos);
        }

        public static bool IsUnit(int id)
        {
            bool spell; int p;
            return Spell.TryGetValue(id, out spell) && !spell && Power.TryGetValue(id, out p) && p > 0;
        }

        // a chess king / pawn: the units with the highest / lowest power in the deck
        private static Texture2D kingTex, pawnTex;

        private static Texture2D RankTex(bool king)
        {
            var cached = king ? kingTex : pawnTex;
            if (cached != null && Alive(cached)) return cached;
            const int n = 48;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = Math.Abs(x - 23.5f);
                    bool on = false;
                    if (king)
                    {
                        on = (y >= 2 && y < 8 && dx <= 17f)                                                   // base
                          || (y >= 8 && y < 27 && dx <= 13f - (y - 8) * 6f / 19f)                              // body
                          || (y >= 27 && y < 31 && dx <= 12f)                                                  // collar
                          || (Math.Sqrt(dx * dx + (y - 34f) * (y - 34f)) <= 6f)                                // head
                          || (y >= 38 && y < 47 && dx <= 2.2f) || (y >= 42 && y < 45 && dx <= 6f);             // cross
                    }
                    else
                    {
                        on = (y >= 3 && y < 9 && dx <= 15f)                                                    // base
                          || (y >= 9 && y < 29 && dx <= 11f - (y - 9) * 6f / 20f)                              // body
                          || (y >= 29 && y < 33 && dx <= 9f)                                                   // collar
                          || (Math.Sqrt(dx * dx + (y - 38f) * (y - 38f)) <= 7.5f);                             // head
                    }
                    t.SetPixel(x, y, on ? Color.white : new Color(0f, 0f, 0f, 0f));
                }
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            t.filterMode = FilterMode.Bilinear;
            if (king) kingTex = t; else pawnTex = t;
            return t;
        }

        public static bool HasCard(int id)
        {
            foreach (var e in list.Values) if (e.Ids.Contains(id)) return true;
            return false;
        }

        public static void AddCard(int id)
        {
            int t;
            if (!Tmpl.TryGetValue(id, out t)) return;
            Entry e;
            if (!list.TryGetValue(t, out e)) { e = MakeEntry(id); list[t] = e; }
            if (e.Ids.Contains(id)) return;
            e.Total++;
            e.Ids.Add(id);
            artTries = Math.Min(artTries, 30);
        }

        // called with the cards of my deck/hand when the match starts
        public static void BuildList(IEnumerable<int> ids)
        {
            if (list.Count > 0) return;
            foreach (var id in ids)
            {
                int t;
                if (!Tmpl.TryGetValue(id, out t)) continue;
                Entry e;
                if (!list.TryGetValue(t, out e)) { e = MakeEntry(id); list[t] = e; }
                e.Total++;
                e.Ids.Add(id);
            }
        }

        private static string Name(int id)
        {
            string n;
            return Names.TryGetValue(id, out n) ? n : "#" + id;
        }

        private static string Pct(double p) { return Math.Round(p * 100).ToString("0") + "%"; }

        // chance that the next card drawn is this card
        private static double TopChance(IEnumerable<int> idsInDeck)
        {
            double tracked = 0;
            foreach (var kv in Prob) if (kv.Value.Length > 0) tracked += kv.Value[0];
            int untracked = DeckIds.Count(id => !Prob.ContainsKey(id));
            double each = untracked > 0 ? Math.Max(0, 1 - tracked) / untracked : 0;
            double sum = 0;
            foreach (var id in idsInDeck)
            {
                double[] row;
                sum += Prob.TryGetValue(id, out row) && row.Length > 0 ? row[0] : each;
            }
            return sum;
        }

        private static void Label(float x, float y, float w, float h, string text, Color color, TextAnchor align)
        {
            Ui.Label(new Rect(x, y, w, h), text, color, align, curSize, curBold, false);
        }

        // ---- moving / resizing with the mouse: drag a header to move, drag the corner grip to resize (both windows have their own) ----
        private static Rect[] headers = new Rect[2];
        private static Rect[] grips = new Rect[2];
        private static int dragging = -1, resizing = -1;
        private static Vector2 dragOff, resStart;
        private static int resStartW, resStartScale;
        private static float orderW = 416f;

        private static void HandleMouse()
        {
            var mp = new Vector2(Ui.Mx, Ui.My);
            if (Ui.Down)
            {
                for (int i = 0; i < 2 && resizing < 0 && dragging < 0; i++)
                {
                    if (grips[i].width > 0 && grips[i].Contains(mp)) { resizing = i; resStart = mp; resStartW = W; resStartScale = OScale; }
                }
                for (int i = 0; i < 2 && resizing < 0 && dragging < 0; i++)
                {
                    if (headers[i].width > 0 && headers[i].Contains(mp) && !(i == 0 && (gear.Contains(mp) || resetBtn.Contains(mp))))
                    {
                        dragging = i;
                        if (i == 1 && OX < 0) { OX = (int)headers[1].x; OY = (int)headers[1].y; }
                        dragOff = i == 0 ? new Vector2(mp.x - X, mp.y - Y) : new Vector2(mp.x - OX, mp.y - OY);
                    }
                }
            }
            else if (Ui.Held)
            {
                if (dragging == 0) { X = (int)(mp.x - dragOff.x); Y = (int)(mp.y - dragOff.y); }
                else if (dragging == 1) { OX = (int)(mp.x - dragOff.x); OY = (int)(mp.y - dragOff.y); }
                else if (resizing == 0) { W = Math.Max(200, Math.Min(900, resStartW + (int)(mp.x - resStart.x))); }
                else if (resizing == 1) { OScale = Math.Max(50, Math.Min(250, (int)(resStartScale * (orderW + (mp.x - resStart.x)) / orderW))); }
            }
            if (Ui.Up && (dragging >= 0 || resizing >= 0))
            {
                dragging = -1; resizing = -1;
                Probe.SaveConfig();
            }
            else if (Ui.Up && SettingsDirty) { SettingsDirty = false; Probe.SaveConfig(); }
        }

        private static void ShadowLabel(float x, float y, float w, float h, string text, Color color, TextAnchor align)
        {
            Ui.Label(new Rect(x, y, w, h), text, color, align, curSize, curBold, true);
        }

        // the card art as a banner over the whole row: the tall 128x256 art is drawn wide and only a slice of it shows through the row
        private static void DrawBanner(Rect r, Texture2D tex, float k, float dim = 0.18f)
        {
            // the outer edge columns of the art are junk (a light bar on the right of some pictures): the shown part is a bit
            // narrower than the whole art, so that the edges are cut off
            float bw = r.width * 1.12f, bh = bw * 2f;   // art is 128x256 / 256x512
            float u0 = 0.03f / 1.12f, uw = 1f / 1.12f;
            float f = Math.Max(0, Math.Min(80, Focus)) / 100f;
            float vh = Math.Min(1f, r.height / bh);
            float v0 = Math.Max(0f, 1f - f - vh);
            Ui.Pic(r, tex, new Rect(u0, v0, uw, vh), new Color(k, k, k, 1f));
            Ui.Dim(r, new Color(0f, 0f, 0f, dim));
        }

        public static void Draw()
        {
            if (!Visible || DeckSize == 0) return;
            HandleMouse();
            float scale = W / 340f;   // everything of the list (rows, text, images) scales with its width
            RowH = Math.Max(20, (int)Math.Round(38 * scale));
            FontSize = Math.Max(8, (int)Math.Round(16 * scale));
            curSize = FontSize; curBold = false;
            float lineH = FontSize + 8;
            float x = X;
            headers[0] = new Rect(); headers[1] = new Rect(); grips[0] = new Rect(); grips[1] = new Rect();
            float orderX = X + W + 8;
            var window = new Color(0.06f, 0.06f, 0.08f, 0.88f);

            // ---- deck list ----
            if (list.Count > 0)
            {
                // cards of one kind that got different changes are listed separately (e.g. one Offering buffed, the other not)
                bool showStatus = StatAlways || Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);   // the status column right of the list
                var rows = new List<Entry>();
                foreach (var e0 in list.Values)
                {
                    var groups = e0.Ids.GroupBy(id => Mods.GetInfo(id).Key).ToList();
                    if (groups.Count <= 1) { e0.Info = groups.Count == 1 ? Mods.GetInfo(groups[0].First()) : null; rows.Add(e0); continue; }
                    foreach (var g in groups)
                        rows.Add(new Entry { Name = e0.Name, Prov = e0.Prov, Art = e0.Art, Power = e0.Power, Spell = e0.Spell, Gold = e0.Gold, Total = g.Count(), Ids = g.ToList(), Info = Mods.GetInfo(g.First()) });
                }
                rows = rows.OrderByDescending(e => e.Prov).ThenBy(e => e.Name).ThenBy(e => e.Info != null && e.Info.Key.Length > 0 ? 1 : 0).ToList();
                float w = W;
                float totalH = lineH * 2 + 6 + rows.Count * RowH + 14;
                Ui.Box(new Rect(x, Y, w, totalH), window, true);
                headers[0] = new Rect(x, Y, w, lineH * 2 + 6);
                float y = Y + 6;
                // deck name and win rate on top of the tracker
                Label(x + 8, y, w - 16, lineH, DeckStats.Name.Length > 0 ? DeckStats.Name : "My deck", new Color(1f, 0.85f, 0.4f), TextAnchor.MiddleLeft);
                Label(x + 8, y, w - 16, lineH, DeckStats.Summary(), new Color(0.85f, 0.85f, 0.85f), TextAnchor.MiddleRight);
                y += lineH;
                Label(x + 8, y, w - 16, lineH, "Deck (" + DeckSize + ")", new Color(0.8f, 0.8f, 0.8f), TextAnchor.MiddleLeft);
                gear = new Rect(x + w - FontSize * 4.2f - 8, y + 1, FontSize * 4.2f, lineH - 2);
                if (Ui.Button(gear, "Set", FontSize)) SettingsOpen = !SettingsOpen;
                resetBtn = new Rect(gear.x - FontSize * 5.2f - 4, y + 1, FontSize * 5.2f, lineH - 2);   // two clicks: the first one only asks
                bool armed = Time.realtimeSinceStartup < resetArmedUntil;
                if (Ui.Button(resetBtn, armed ? "Sure?" : "Reset stats", FontSize))
                {
                    if (armed) { DeckStats.Reset(); resetArmedUntil = 0f; }
                    else resetArmedUntil = Time.realtimeSinceStartup + 3f;
                }
                y += lineH;
                foreach (var e in rows)
                {
                    var inDeck = e.Ids.Where(DeckIds.Contains).ToList();
                    int remaining = inDeck.Count;
                    bool gone = remaining == 0, part = remaining < e.Total;
                    Color c = gone ? new Color(0.3f, 0.3f, 0.3f) : (part ? new Color(0.85f, 0.85f, 0.85f) : Color.white);
                    float ry = y + 2;                                   // a gap between the cards
                    int fsz = Math.Max(8, (int)Math.Round(FontSize * (e.Gold ? GoldSize : BronzeSize) / 100f));   // text of this card (settings)
                    curSize = fsz;
                    curBold = e.Gold ? GoldBold : BronzeBold;
                    float h = RowH - 6;
                    var rr = new Rect(x + 4, ry, w - 8, h);
                    Texture2D tex;
                    float k = gone ? 0.12f : (part ? 0.65f : 1f);
                    if (art.TryGetValue(e.Art, out tex) && Alive(tex)) DrawBanner(rr, tex, k, gone ? 0.55f : 0.18f);
                    else Ui.Box(rr, new Color(0.14f, 0.14f, 0.17f, 1f));   // placeholder while there is no picture
                    // a frame around every card: gold for gold / silver cards, bronze for the rest; dimmed when all copies are drawn
                    float fa = gone ? 0.3f : 1f;
                    Color fc = e.Gold ? new Color(0.95f * fa, 0.72f * fa, 0.22f * fa, 1f) : new Color(0.5f * fa, 0.42f * fa, 0.3f * fa, 1f);
                    Ui.Edges(rr, e.Gold ? 3f : 2f, fc);
                    float px = x + 14;
                    if (e.Spell)   // spells (not units) have a star in front
                    {
                        float ss = fsz * 1.3f;
                        float sk = gone ? 0.4f : 1f;
                        Ui.Pic(new Rect(px, ry + (h - ss) / 2, ss, ss), Star(), new Rect(0f, 0f, 1f, 1f), new Color(sk, sk, sk, 1f));
                    }
                    Color provCol = gone ? c : (part ? new Color(0.9f, 0.76f, 0.4f) : new Color(1f, 0.85f, 0.45f));
                    ShadowLabel(px + fsz * 1.7f, ry, fsz * 2f, h, e.Prov.ToString(), provCol, TextAnchor.MiddleLeft);
                    Color nameCol = gone ? c : (e.Gold ? new Color(1f, 0.9f, 0.55f) : c);
                    float right = 8f;
                    if (e.Total > 1)   // just text on the picture, no box
                    {
                        float bw = fsz * 2.4f;
                        ShadowLabel(x + w - 12 - bw, ry, bw, h, "x" + (gone || !part ? e.Total : remaining), gone ? c : new Color(1f, 0.92f, 0.75f), TextAnchor.MiddleRight);
                        right += bw + 4;
                    }
                    ShadowLabel(px + fsz * 3.9f, ry, w - fsz * 3.9f - 14 - right, h, e.Name, nameCol, TextAnchor.MiddleLeft);
                    if (showStatus) DrawStatus(e.Info, x + w + 6f, ry, h, fsz, !gone);
                    curSize = FontSize; curBold = false;
                    y += RowH;
                }
                grips[0] = new Rect(x + w - 18, Y + totalH - 18, 16, 16);
                Label(grips[0].x, grips[0].y, grips[0].width, grips[0].height, "//", new Color(1f, 0.85f, 0.4f), TextAnchor.MiddleCenter);
                orderX = x + w + 8;

                if (SettingsOpen)
                {
                    float sy = Y + totalH + 6;
                    float sh = lineH * 16 + 16;
                    Ui.Box(new Rect(x, sy, w, sh), window, true);
                    float yy = sy + 6;
                    Label(x + 8, yy, w - 16, lineH, "Settings", new Color(1f, 0.85f, 0.4f), TextAnchor.MiddleLeft);
                    yy += lineH;
                    bool nb = Ui.Toggle(new Rect(x + 8, yy, w - 16, lineH), AlwaysBase, "Always show base power (else hold Alt)", FontSize);
                    if (nb != AlwaysBase) { AlwaysBase = nb; SettingsDirty = true; }
                    yy += lineH;
                    Label(x + 8, yy, w * 0.35f, lineH, "Opacity " + (int)Math.Round(Alpha * 100) + "%", Color.white, TextAnchor.MiddleLeft);
                    float na = Ui.Slider(1, new Rect(x + 8 + w * 0.38f, yy, w * 0.55f, lineH), Alpha * 100f, 25f, 100f) / 100f;
                    if (Math.Abs(na - Alpha) > 0.001f) { Alpha = na; SettingsDirty = true; }
                    yy += lineH;
                    for (int g = 0; g < 2; g++)   // text style of the gold and of the bronze cards
                    {
                        bool gold = g == 0;
                        Label(x + 8, yy, w * 0.3f, lineH, (gold ? "Gold " : "Bronze ") + (gold ? GoldSize : BronzeSize) + "%", gold ? new Color(1f, 0.85f, 0.4f) : new Color(0.85f, 0.7f, 0.55f), TextAnchor.MiddleLeft);
                        bool nbold = Ui.Toggle(new Rect(x + 8 + w * 0.3f, yy, w * 0.22f, lineH), gold ? GoldBold : BronzeBold, "Bold", FontSize);
                        float nsz = Ui.Slider(2 + g, new Rect(x + 8 + w * 0.55f, yy, w * 0.38f, lineH), gold ? GoldSize : BronzeSize, 70f, 160f);
                        int nsi = (int)Math.Round(nsz);
                        if (gold) { if (nbold != GoldBold || nsi != GoldSize) { GoldBold = nbold; GoldSize = nsi; SettingsDirty = true; } }
                        else { if (nbold != BronzeBold || nsi != BronzeSize) { BronzeBold = nbold; BronzeSize = nsi; SettingsDirty = true; } }
                        yy += lineH;
                    }
                    bool nsa = Ui.Toggle(new Rect(x + 8, yy, w - 16, lineH), StatAlways, "Status always shown (else hold Shift)", FontSize);
                    if (nsa != StatAlways) { StatAlways = nsa; SettingsDirty = true; }
                    yy += lineH;
                    Label(x + 8, yy, w * 0.42f, lineH, "Status size " + TagSize + "%", new Color(0.5f, 1f, 0.5f), TextAnchor.MiddleLeft);
                    float nts = Ui.Slider(4, new Rect(x + 8 + w * 0.45f, yy, w * 0.48f, lineH), TagSize, 60f, 250f);
                    if ((int)Math.Round(nts) != TagSize) { TagSize = (int)Math.Round(nts); SettingsDirty = true; }
                    yy += lineH;
                    Label(x + 8, yy, w * 0.42f, lineH, "Status opacity " + StatAlpha + "%", new Color(0.5f, 1f, 0.5f), TextAnchor.MiddleLeft);
                    float nta = Ui.Slider(5, new Rect(x + 8 + w * 0.45f, yy, w * 0.48f, lineH), StatAlpha, 30f, 100f);
                    if ((int)Math.Round(nta) != StatAlpha) { StatAlpha = (int)Math.Round(nta); SettingsDirty = true; }
                    yy += lineH;
                    bool nsb = Ui.Toggle(new Rect(x + 8, yy, w - 16, lineH), StatBold, "Status bold", FontSize);
                    if (nsb != StatBold) { StatBold = nsb; SettingsDirty = true; }
                    yy += lineH;
                    bool nas = Ui.Toggle(new Rect(x + 8, yy, w - 16, lineH), Mods.ShowAssim, "Assimilate tags", FontSize);
                    if (nas != Mods.ShowAssim) { Mods.ShowAssim = nas; SettingsDirty = true; }
                    yy += lineH;
                    bool npt = Ui.Toggle(new Rect(x + 8, yy, w - 16, lineH), ProvTracker.Show, "Opponent provision tracker", FontSize);
                    if (npt != ProvTracker.Show) { ProvTracker.Show = npt; SettingsDirty = true; }
                    yy += lineH;
                    bool nmm = Ui.Toggle(new Rect(x + 8, yy, w - 16, lineH), MatchHud.ShowMmr, "MMR under the names", FontSize);
                    if (nmm != MatchHud.ShowMmr) { MatchHud.ShowMmr = nmm; SettingsDirty = true; }
                    yy += lineH;
                    bool ndf = Ui.Toggle(new Rect(x + 8, yy, w - 16, lineH), MatchHud.ShowDiff, "Point difference", FontSize);
                    if (ndf != MatchHud.ShowDiff) { MatchHud.ShowDiff = ndf; SettingsDirty = true; }
                    yy += lineH;
                    Label(x + 8, yy, w * 0.42f, lineH, "Tracker size " + ProvTracker.Size + "%", new Color(0.5f, 0.8f, 1f), TextAnchor.MiddleLeft);
                    float nps = Ui.Slider(6, new Rect(x + 8 + w * 0.45f, yy, w * 0.48f, lineH), ProvTracker.Size, 60f, 220f);
                    if ((int)Math.Round(nps) != ProvTracker.Size) { ProvTracker.Size = (int)Math.Round(nps); SettingsDirty = true; }
                    yy += lineH;
                    Label(x + 8, yy, w * 0.42f, lineH, "Tracker opacity " + ProvTracker.Alpha + "%", new Color(0.5f, 0.8f, 1f), TextAnchor.MiddleLeft);
                    float npa = Ui.Slider(7, new Rect(x + 8 + w * 0.45f, yy, w * 0.48f, lineH), ProvTracker.Alpha, 25f, 100f);
                    if ((int)Math.Round(npa) != ProvTracker.Alpha) { ProvTracker.Alpha = (int)Math.Round(npa); SettingsDirty = true; }
                    yy += lineH;
                    // (the deck name is learned from the menu; the text field of the IMGUI version is gone)
                }
            }
            else { gear = new Rect(); resetBtn = new Rect(); }

            // ---- known order (own position and size) ----
            float ox = OX >= 0 ? OX : orderX, oy = OY >= 0 ? OY : Y;
            FontSize = Math.Max(8, (int)Math.Round(16 * OScale / 100f));
            curSize = FontSize; curBold = false;
            DrawOrder(ox, oy, FontSize + 8);
            if (OX < 0 && headers[1].width > 0) { OX = (int)ox; OY = (int)oy; }   // from now on the order window is independent of the list
        }

        private static string Group(IEnumerable<int> ids)
        {
            var groups = ids.GroupBy(Name).Select(g => g.Count() > 1 ? g.Key + " x" + g.Count() : g.Key).ToList();
            return groups.Count > 4 ? string.Join(" / ", groups.Take(3)) + " / +" + (groups.Count - 3) : string.Join(" / ", groups);
        }

        private static void DrawOrder(float x, float oy, float lineH)
        {
            if (Prob.Count == 0) return;
            int shown = Math.Min(DeckSize, 40);

            // every position gets the provision that most of its probability mass belongs to; a run of positions with the same
            // provision is a "bracket" (e.g. 3 cards of provision 10 on positions 3-5: each of them 33 % per position)
            var dominant = new int[shown];
            for (int i = 0; i < shown; i++)
            {
                var mass = new Dictionary<int, double>();
                foreach (var kv in Prob)
                {
                    if (i >= kv.Value.Length) continue;
                    int p = Prov.ContainsKey(kv.Key) ? Prov[kv.Key] : 0;
                    double m;
                    mass.TryGetValue(p, out m);
                    mass[p] = m + kv.Value[i];
                }
                dominant[i] = -1;
                if (mass.Count > 0)
                {
                    var top = mass.OrderByDescending(kv => kv.Value).First();
                    if (top.Value >= 0.5) dominant[i] = top.Key;
                }
            }

            // a position where one card has (nearly) all the probability is listed on its own with its exact card
            var certain = new int[shown];
            for (int i = 0; i < shown; i++)
            {
                certain[i] = 0;
                foreach (var kv in Prob)
                    if (i < kv.Value.Length && kv.Value[i] >= 0.95) { certain[i] = kv.Key; break; }
            }
            int certainCount = certain.Count(c => c != 0);
            int maxLines = Math.Max(MaxLines, certainCount > 0 ? shown : 0);

            var lines = new List<KeyValuePair<string, Color>>();
            int pos = 0;
            while (pos < shown && lines.Count < maxLines)
            {
                if (certain[pos] != 0)
                {
                    int cid = certain[pos];
                    lines.Add(new KeyValuePair<string, Color>((pos + 1) + ". [" + (Prov.ContainsKey(cid) ? Prov[cid] : 0) + "] " + Name(cid) + " 100%", new Color(0.55f, 1f, 0.55f)));
                    pos++;
                    continue;
                }
                int end = pos;
                while (end + 1 < shown && certain[end + 1] == 0 && dominant[end + 1] == dominant[pos]) end++;
                int len = end - pos + 1;
                string range = len == 1 ? (pos + 1) + "." : (pos + 1) + "-" + (end + 1) + ".";
                if (dominant[pos] < 0)
                {
                    lines.Add(new KeyValuePair<string, Color>(range + " ?", new Color(0.6f, 0.6f, 0.6f)));
                }
                else
                {
                    int p = dominant[pos];
                    var cards = new List<KeyValuePair<int, double>>();   // card, its average chance per position of the run
                    foreach (var kv in Prob)
                    {
                        if ((Prov.ContainsKey(kv.Key) ? Prov[kv.Key] : 0) != p) continue;
                        double avg = 0;
                        for (int i = pos; i <= end; i++) avg += i < kv.Value.Length ? kv.Value[i] : 0;
                        avg /= len;
                        if (avg >= Math.Min(MinShown, 0.5 / len)) cards.Add(new KeyValuePair<int, double>(kv.Key, avg));
                    }
                    double best = cards.Count > 0 ? cards.Max(c => c.Value) : 0;
                    string text = range + " [" + p + "] ";
                    if (cards.Count == 0) text += "?";
                    else if (cards.Count == 1) text += Name(cards[0].Key) + " " + Pct(cards[0].Value);
                    else
                    {
                        text += Group(cards.Select(c => c.Key));
                        double lo = cards.Min(c => c.Value), hi = cards.Max(c => c.Value);
                        text += Math.Abs(hi - lo) < 0.03 ? "  " + Pct(hi) + " each" : "  " + Pct(lo) + "-" + Pct(hi);
                    }
                    Color col = best >= 0.95 ? new Color(0.55f, 1f, 0.55f) : (best >= 0.5 ? new Color(1f, 0.9f, 0.4f) : new Color(1f, 0.65f, 0.35f));
                    lines.Add(new KeyValuePair<string, Color>(text, col));
                }
                pos = end + 1;
            }
            if (lines.Count == 0 || lines.All(l => l.Key.EndsWith(" ?"))) return;

            var elsewhere = Prob.Where(kv => kv.Value.Length == 0 || kv.Value.Max() < MinShown).Select(kv => kv.Key).ToList();
            if (elsewhere.Count > 0) lines.Add(new KeyValuePair<string, Color>("In deck: " + Group(elsewhere), new Color(0.5f, 0.85f, 1f)));

            float w = FontSize * 26f;
            orderW = w;
            float boxH = (lines.Count + 1) * lineH + 12 + 14;
            Ui.Box(new Rect(x, oy, w, boxH), new Color(0.06f, 0.06f, 0.08f, 0.88f), true);
            float y = oy + 6;
            headers[1] = new Rect(x, oy, w, lineH + 6);
            grips[1] = new Rect(x + w - 18, oy + boxH - 18, 16, 16);
            Label(grips[1].x, grips[1].y, grips[1].width, grips[1].height, "//", new Color(1f, 0.85f, 0.4f), TextAnchor.MiddleCenter);
            Label(x + 8, y, w - 16, lineH, "Deck order (top first), [provision]", new Color(1f, 0.85f, 0.4f), TextAnchor.MiddleLeft);
            y += lineH;
            foreach (var l in lines)
            {
                Label(x + 8, y, w - 16, lineH, l.Key, l.Value, TextAnchor.MiddleLeft);
                y += lineH;
            }
        }
    }

    internal static class Probe
    {
        private class CauseInfo { public float Time; public string Type; public string Player; public int Template; public string Name; }

        private static BepInEx.Logging.ManualLogSource log;
        private static readonly object gate = new object();
        private static int errors;

        private static Type handlerType;
        private static object handler;
        private static IntPtr lastController = IntPtr.Zero;
        private static string lastSnapshot = "";
        private static int historyCount;

        // deck tracking
        private static List<int> prevIds;
        private static string localId = "";
        public static string LocalId { get { return localId; } }
        private static CauseInfo lastCause;
        // Marine choices counted at the moment of the choice (the move itself shows up in the deck only at the next turn start)
        public static readonly Dictionary<int, int> MarinePending = new Dictionary<int, int>();
        public static string CardName(int id) { return Nm(id); }
        public static void MarineChose(int cardId)
        {
            Mods.Add(cardId, "MARINE", 1, 0);
            int n; MarinePending.TryGetValue(cardId, out n); MarinePending[cardId] = n + 1;
        }
        private static bool revealPending;
        private static int peekPending;
        private static string revealBy = "", sortBy = "", peekBy = "";
        // cards that sort the deck by provision when played (TemplateId); more via "sort <TemplateId>" in overlay.cfg
        private static readonly HashSet<int> sortSet = new HashSet<int> { 203092 }; // Jan Calveit
        private static float sortPendingTime = -1f;
        private static readonly Dictionary<int, int> provision = Overlay.Prov;
        // cards that show the top N cards of the deck when played (TemplateId -> N); more can be added in overlay.cfg as "peek <TemplateId> <N>"
        private static readonly Dictionary<int, int> peekMap = new Dictionary<int, int> { { 202447, 3 } }; // War Council
        private static readonly HashSet<int> revealSet = new HashSet<int> { 202786 }; // Maxii Van Dekkar; more via "reveal <TemplateId>" in overlay.cfg
        private static readonly Dictionary<int, string> prevLoc = new Dictionary<int, string>();
        private static readonly HashSet<int> seenMine = new HashSet<int>();
        private static bool seeded;
        // not one of my cards of the match start (e.g. a card of the opponent's graveyard offered in a picker window)
        public static bool NotMyStart(int id) { return seeded && startIds.Count > 0 && !startIds.Contains(id); }
        private static readonly HashSet<int> startIds = new HashSet<int>();   // all my cards (every zone) in the first snapshot of the match = my starting deck, leader, stratagem
        private static readonly Dictionary<int, string> moveFrom = new Dictionary<int, string>(); // zone each card left in this tick

        private const BindingFlags Decl = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        public static void Init(BepInEx.Logging.ManualLogSource source)
        {
            log = source;
            LoadConfig();
        }

        // overlay.cfg: "reveal <TemplateId>" (a card whose play shows the player his whole deck order), "x", "y", "size", "lines"
        private static void LoadConfig()
        {
            string path = Path.Combine(Plugin.Dir, "overlay.cfg");
            if (!File.Exists(path))
                File.WriteAllText(path, "# reveal <TemplateId>: playing this card shows you the order of your deck\r\n# sort <TemplateId>: playing this card sorts your deck by provision\r\n# peek <TemplateId> <N>: playing this card shows the top N cards\r\nreveal 202786\r\ndebuglog 0\r\nx 20\r\ny 120\r\nw 340\r\nfocus 20\r\nlines 10\r\n");
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var p = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                int v, n;
                if (p.Length >= 3 && p[0].ToLowerInvariant() == "peek" && int.TryParse(p[1], out v) && int.TryParse(p[2], out n)) { peekMap[v] = n; continue; }
                if (p.Length < 2 || !int.TryParse(p[1], out v)) continue;
                switch (p[0].ToLowerInvariant())
                {
                    case "reveal": revealSet.Add(v); break;
                    case "sort": sortSet.Add(v); break;
                    case "x": Overlay.X = v; break;
                    case "y": Overlay.Y = v; break;
                    case "w": Overlay.W = v; break;
                    case "alwaysbase": Overlay.AlwaysBase = v != 0; break;
                    case "goldbold": Overlay.GoldBold = v != 0; break;
                    case "bronzebold": Overlay.BronzeBold = v != 0; break;
                    case "goldsize": Overlay.GoldSize = Math.Max(70, Math.Min(160, v)); break;
                    case "bronzesize": Overlay.BronzeSize = Math.Max(70, Math.Min(160, v)); break;
                    case "tagsize": Overlay.TagSize = Math.Max(60, Math.Min(250, v)); break;
                    case "statalpha": Overlay.StatAlpha = Math.Max(30, Math.Min(100, v)); break;
                    case "statbold": Overlay.StatBold = v != 0; break;
                    case "statalways": Overlay.StatAlways = v != 0; break;
                    case "assim": Mods.ShowAssim = v != 0; break;
                    case "provshow": ProvTracker.Show = v != 0; break;
                    case "provalpha": ProvTracker.Alpha = Math.Max(25, Math.Min(100, v)); break;
                    case "provx": ProvTracker.PX = v; break;
                    case "provy": ProvTracker.PY = v; break;
                    case "mmrshow": MatchHud.ShowMmr = v != 0; break;
                    case "diffshow": MatchHud.ShowDiff = v != 0; break;
                    case "diffx": MatchHud.DX = v; break;
                    case "diffy": MatchHud.DY = v; break;
                    case "provsize": ProvTracker.Size = Math.Max(60, Math.Min(220, v)); break;
                    case "debuglog": DebugLog = v != 0; break;
                    case "alpha": Overlay.Alpha = Math.Max(25, Math.Min(100, v)) / 100f; break;
                    case "ox": Overlay.OX = v; break;
                    case "oy": Overlay.OY = v; break;
                    case "os": Overlay.OScale = v; break;
                    case "focus": Overlay.Focus = v; break;
                    case "lines": Overlay.MaxLines = v; break;
                }
            }
        }

        // the position and size set with the mouse are written back to overlay.cfg (the other lines stay)
        public static void SaveConfig()
        {
            try
            {
                string path = Path.Combine(Plugin.Dir, "overlay.cfg");
                var keep = new List<string>();
                if (File.Exists(path))
                    foreach (var raw in File.ReadAllLines(path))
                    {
                        var key = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                        if (key != null && (key == "x" || key == "y" || key == "w" || key == "rowh" || key == "size" || key == "ox" || key == "oy" || key == "os" || key == "alwaysbase" || key == "alpha" || key == "goldbold" || key == "bronzebold" || key == "goldsize" || key == "bronzesize" || key == "tagsize" || key == "statalpha" || key == "statbold" || key == "statalways" || key == "assim" || key == "provshow" || key == "provsize" || key == "provalpha" || key == "provx" || key == "provy" || key == "mmrshow" || key == "diffshow" || key == "diffx" || key == "diffy")) continue;
                        keep.Add(raw);
                    }
                keep.Add("x " + Overlay.X); keep.Add("y " + Overlay.Y); keep.Add("w " + Overlay.W); keep.Add("ox " + Overlay.OX); keep.Add("oy " + Overlay.OY); keep.Add("os " + Overlay.OScale); keep.Add("alwaysbase " + (Overlay.AlwaysBase ? 1 : 0)); keep.Add("alpha " + (int)Math.Round(Overlay.Alpha * 100));
                keep.Add("goldbold " + (Overlay.GoldBold ? 1 : 0)); keep.Add("goldsize " + Overlay.GoldSize); keep.Add("bronzebold " + (Overlay.BronzeBold ? 1 : 0)); keep.Add("bronzesize " + Overlay.BronzeSize); keep.Add("tagsize " + Overlay.TagSize); keep.Add("statalpha " + Overlay.StatAlpha); keep.Add("statbold " + (Overlay.StatBold ? 1 : 0)); keep.Add("statalways " + (Overlay.StatAlways ? 1 : 0)); keep.Add("assim " + (Mods.ShowAssim ? 1 : 0)); keep.Add("provshow " + (ProvTracker.Show ? 1 : 0)); keep.Add("provsize " + ProvTracker.Size); keep.Add("provalpha " + ProvTracker.Alpha); if (ProvTracker.PX >= 0) { keep.Add("provx " + ProvTracker.PX); keep.Add("provy " + ProvTracker.PY); } keep.Add("mmrshow " + (MatchHud.ShowMmr ? 1 : 0)); keep.Add("diffshow " + (MatchHud.ShowDiff ? 1 : 0)); if (MatchHud.DX >= 0) { keep.Add("diffx " + MatchHud.DX); keep.Add("diffy " + MatchHud.DY); }
                File.WriteAllLines(path, keep.ToArray());
            }
            catch (Exception ex) { Write("config save failed: " + ex.Message); }
        }

        // developer log (match.log): off unless "debuglog 1" is in overlay.cfg
        public static bool DebugLog;

        public static void Write(string text)
        {
            if (!DebugLog) return;
            lock (gate)
            {
                File.AppendAllText(Path.Combine(Plugin.Dir, "match.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + "\r\n");
            }
        }

        public static void Error(Exception ex)
        {
            errors++;
            if (errors <= 10) { Write("ERROR " + ex); log.LogError(ex.ToString()); }   // errors always go to the BepInEx log
        }

        // ---- reflection helpers (the interop proxies are ordinary managed classes) ----

        public static Type FindType(string fullName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name;
                try { name = assembly.GetName().Name; } catch (Exception) { continue; }
                if (name != "Assembly-CSharp") continue;
                var type = assembly.GetType(fullName, false);
                if (type != null) return type;
            }
            return null;
        }

        public static object Get(object o, string name)
        {
            if (o == null) return null;
            for (Type t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                try
                {
                    var p = t.GetProperty(name, Decl);
                    if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(o);
                    var f = t.GetField(name, Decl);
                    if (f != null) return f.GetValue(o);
                }
                catch (Exception) { return null; }
            }
            return null;
        }

        // a property whose type has this (short) name, e.g. "CardManager"
        public static object GetByTypeName(object o, string typeName)
        {
            if (o == null) return null;
            for (Type t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var p in t.GetProperties(Decl))
                {
                    try
                    {
                        if (p.PropertyType.Name != typeName || p.GetIndexParameters().Length != 0) continue;
                        var v = p.GetValue(o);
                        if (v != null) return v;
                    }
                    catch (Exception) { }
                }
            }
            return null;
        }

        internal static string Str(object o) { return o == null ? "" : o.ToString(); }

        internal static int Int(object o)
        {
            try { return o == null ? 0 : Convert.ToInt32(o); } catch (Exception) { return 0; }
        }

        private static bool Bool(object o)
        {
            try { return o != null && Convert.ToBoolean(o); } catch (Exception) { return false; }
        }

        // simple (number, string, enum) properties of an object, for the one-time description of players
        public static string Describe(object o)
        {
            if (o == null) return "null";
            var sb = new StringBuilder(o.GetType().Name + " {");
            int n = 0;
            for (Type t = o.GetType(); t != null && t != typeof(object) && n < 60; t = t.BaseType)
            {
                foreach (var p in t.GetProperties(Decl))
                {
                    if (p.Name.StartsWith("Native") || p.GetIndexParameters().Length != 0) continue;
                    var pt = p.PropertyType;
                    if (!(pt.IsPrimitive || pt == typeof(string) || pt.IsEnum)) continue;
                    try { sb.Append(' ').Append(p.Name).Append('=').Append(Str(p.GetValue(o))); n++; } catch (Exception) { }
                }
            }
            return sb.Append(" }").ToString();
        }

        // ---- the match ----

        // true if a match is running
        public static bool Tick()
        {
            if (handlerType == null) handlerType = FindType("GwentVisuals.BattleHandler");
            if (handlerType == null) return false;

            object controller = handler != null ? Get(handler, "GameController") : null;
            if (controller == null)
            {
                handler = null;
                var found = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.From(handlerType));
                if (found == null || found.Length == 0) { ResetMatch(); return false; }
                handler = Activator.CreateInstance(handlerType, new object[] { found[0].Pointer });
                controller = Get(handler, "GameController");
                if (controller == null) return false;
            }

            var pointer = ((Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)controller).Pointer;
            if (pointer != lastController)
            {
                lastController = pointer;
                ResetMatch();
                Write("=== new GameController " + pointer);
                DescribeMatch(controller);
            }
            History(controller);   // first: it tells the cause of what Snapshot sees changing
            Snapshot(controller);
            return true;
        }

        private static void ResetMatch()
        {
            DeckStats.EndMatch();
            lastSnapshot = "";
            historyCount = 0;
            ProvTracker.Reset();
            MatchHud.Reset();
            prevIds = null;
            lastCause = null;
            Mods.Clear();
            MarinePending.Clear();
            revealPending = false;
            peekPending = 0;
            sortPendingTime = -1f;
            provision.Clear();
            prevLoc.Clear();
            seenMine.Clear();
            seeded = false;
            startIds.Clear();
            Overlay.Prob.Clear();
            Overlay.DeckIds = new List<int>();
            Overlay.DeckSize = 0;
            Overlay.Names.Clear();
            Overlay.Tmpl.Clear();
            Overlay.Art.Clear();
            Overlay.ResetList();
        }

        private static void DescribeMatch(object controller)
        {
            var pm = GetByTypeName(controller, "PlayerManager");
            Write("PlayerManager: " + (pm != null ? "found" : "NOT FOUND") + ", CardManager: " + (GetByTypeName(controller, "CardManager") != null ? "found" : "NOT FOUND")
                + ", BoardManager: " + (GetByTypeName(controller, "BoardManager") != null ? "found" : "NOT FOUND"));
            if (pm == null) return;
            Write("LocalUserId=" + Str(Get(pm, "LocalUserId")) + " BottomPlayerId=" + Str(Get(pm, "BottomPlayerId")));
            var players = Get(pm, "Players") as System.Collections.IEnumerable;
            if (players == null) return;
            foreach (var player in players)
            {
                if (player == null) continue;
                Write("PLAYER " + Describe(player));
                Write("  Info " + Describe(Get(player, "Info")));
                Write("  DeckState " + Describe(Get(player, "DeckState")));
            }
        }

        private static readonly string[] Detailed = { "Deck", "Hand", "Graveyard", "MulliganStack", "RevealStack", "Void", "Leader" };

        private static void Snapshot(object controller)
        {
            var cm = GetByTypeName(controller, "CardManager");
            var pm = GetByTypeName(controller, "PlayerManager");
            if (cm == null) return;
            var all = Get(cm, "AllCards") as System.Collections.IEnumerable;
            if (all == null) return;
            string local = Str(Get(pm, "LocalUserId"));
            localId = local;
            try
            {
                foreach (var pl in (Get(pm, "Players") as System.Collections.IEnumerable))
                {
                    if (pl == null) continue;
                    if (Str(Get(pl, "Id")) == local) DeckStats.MyCrowns = Int(Get(pl, "Crowns")); else DeckStats.OppCrowns = Int(Get(pl, "Crowns"));
                    MatchHud.Feed(pl, Str(Get(pl, "Id")) == local);
                }
            }
            catch (Exception) { }

            var zones = new SortedDictionary<string, List<string>>();
            var myDeck = new List<KeyValuePair<int, int>>(); // index, card id
            var current = new Dictionary<int, string>();
            var inMyDeck = new HashSet<int>();
            ProvTracker.HandBegin();
            foreach (var card in all)
            {
                if (card == null) continue;
                int id = Int(Get(card, "Id"));
                if (id == 0) continue;
                var pos = Get(card, "Position");
                if (pos == null || Bool(Get(pos, "IsLimbo"))) continue;
                string player = Str(Get(pos, "PlayerId"));
                string location = Str(Get(pos, "Location"));
                int index = Int(Get(pos, "Index"));
                int template = Int(Get(Get(card, "Definition"), "TemplateId"));
                string name = Str(Get(Get(card, "Template"), "DebugName"));
                string vis = Str(Get(card, "Visibility"));
                string prevName; bool nameChanged = !Overlay.Names.TryGetValue(id, out prevName) || prevName != name;   // an opponent card is hidden (empty template) until it is revealed
                Overlay.Names[id] = name;
                Overlay.Tmpl[id] = template;
                if (player == local && location == "Leader") DeckStats.Leader = name;
                if (location == "Leader") ProvTracker.SeeLeader(player == local, id, name, Int(Get(Get(card, "Template"), "Provision")), card);
                if (nameChanged || !Overlay.Art.ContainsKey(id)) Overlay.Art[id] = Int(Get(Get(card, "Template"), "ArtId"));
                if (nameChanged || !provision.ContainsKey(id)) provision[id] = Int(Get(Get(card, "Template"), "Provision"));
                if (nameChanged || !Overlay.Power.ContainsKey(id))
                {
                    var tpl = Get(card, "Template");
                    string type = Str(Get(tpl, "Type")), tier = Str(Get(tpl, "Tier"));
                    Overlay.Power[id] = Int(Get(tpl, "Power"));
                    Overlay.Spell[id] = type != "Unit";
                    Overlay.Gold[id] = tier == "Gold" || tier == "Silver";
                    if (Overlay.Power.Count <= 40) Write("CARDINFO #" + id + ":" + name + " power " + Overlay.Power[id] + " type " + type + " tier " + tier);
                }
                current[id] = player + " " + location;
                if (player != local && location == "Hand") ProvTracker.HandTick(id);
                if (player == local)
                {
                    if (!seeded) startIds.Add(id);
                    else if (location != "Leader" && !startIds.Contains(id)) Mods.Assimilated(id);   // any card of mine that was not in my starting deck, wherever it is
                }
                if (player == local && location == "Deck")
                {
                    myDeck.Add(new KeyValuePair<int, int>(index, id));
                    inMyDeck.Add(id);
                    try
                    {
                        int cur = Int(Get(card, "Power"));
                        var why = RecentCause();
                        Mods.TrackPower(id, cur, why == null ? "BUFF" : Mods.Short(why.Name));
                    }
                    catch (Exception) { }
                }
                if (player == local && (location == "Deck" || location == "Hand") && seenMine.Add(id) && seeded)
                {
                    Write("NEW CARD in my zones: #" + id + ":" + name + " t" + template + " -> " + location + " " + index);
                    if (location == "Hand" && !Overlay.HasCard(id)) Mods.Assimilated(id);   // created straight into my hand
                }
                string key = player + (player == local ? "(me)" : "") + " " + location;
                List<string> list;
                if (!zones.TryGetValue(key, out list)) { list = new List<string>(); zones[key] = list; }
                list.Add(index.ToString("D3") + ":#" + id + ":t" + template + ":" + name + ":" + vis);
            }
            Mods.ForgetPowerExcept(inMyDeck);
            Mods.UpdateExtremes(inMyDeck, Overlay.IsUnit);
            if (!seeded)
            {
                var starting = new List<int>();
                foreach (var z in zones)
                    if (z.Key.Contains("(me)") && (z.Key.EndsWith(" Deck") || z.Key.EndsWith(" Hand") || z.Key.EndsWith(" MulliganStack")))
                        foreach (var entry in z.Value) starting.Add(int.Parse(entry.Split(':')[1].Substring(1)));
                Overlay.BuildList(starting);
            }
            seeded = true;

            MoveEvents(current);
            myDeck.Sort((a, b) => a.Key.CompareTo(b.Key));
            DeckEvents(myDeck.Select(d => d.Value).ToList());

            var sb = new StringBuilder();
            foreach (var z in zones)
            {
                z.Value.Sort(StringComparer.Ordinal);
                bool detailed = z.Key.Contains("(me)") && Detailed.Any(d => z.Key.EndsWith(" " + d));
                sb.Append(z.Key).Append(" n=").Append(z.Value.Count);
                if (detailed) sb.Append(" [").Append(string.Join(" | ", z.Value)).Append(']');
                sb.AppendLine();
            }
            string snapshot = sb.ToString();
            if (snapshot == lastSnapshot) return;
            lastSnapshot = snapshot;
            Write("SNAPSHOT\r\n" + snapshot);
        }

        // zone changes of single cards that involve a deck (any player), so swaps and graveyard returns are visible
        private static void MoveEvents(Dictionary<int, string> current)
        {
            moveFrom.Clear();
            foreach (var kv in current)
            {
                string old;
                if (prevLoc.TryGetValue(kv.Key, out old) && old != kv.Value) moveFrom[kv.Key] = old;
                if (old != null && old != kv.Value && (old.EndsWith(" Deck") || kv.Value.EndsWith(" Deck")))
                    Write("MOVE #" + kv.Key + ":" + Overlay.Names[kv.Key] + " " + old + " -> " + kv.Value);
                if (old != null && old.EndsWith(" Deck") && !old.StartsWith(localId + " ", StringComparison.Ordinal)) ProvTracker.OnOppDeckMove(kv.Key, kv.Value);
                prevLoc[kv.Key] = kv.Value;
            }
        }

        private static CauseInfo RecentCause()
        {
            if (lastCause == null) return null;
            return Time.realtimeSinceStartup - lastCause.Time < 4f ? lastCause : null;
        }

        private static string Nm(int id) { string n; return Overlay.Names.TryGetValue(id, out n) ? "#" + id + ":" + n : "#" + id; }

        // ---- probability bookkeeping: every row is the distribution of one card over the deck positions ----

        private static double[] OneHot(int n, int i) { var a = new double[n]; if (i >= 0 && i < n) a[i] = 1; return a; }
        private static double[] Uniform(int n) { var a = new double[n]; for (int i = 0; i < n; i++) a[i] = 1.0 / n; return a; }

        private static int ArgMax(double[] a)
        {
            int best = 0;
            for (int i = 1; i < a.Length; i++) if (a[i] > a[best]) best = i;
            return best;
        }

        private static void Normalize(double[] a)
        {
            double sum = 0;
            foreach (var v in a) sum += v;
            if (sum > 1e-9) for (int i = 0; i < a.Length; i++) a[i] /= sum;
        }

        private static void MapRows(Dictionary<int, double[]> rows, int n, Func<double[], double[]> f, int newN)
        {
            foreach (var key in rows.Keys.ToList())
            {
                var a = rows[key];
                rows[key] = a.Length == n ? f(a) : Uniform(newN);
            }
        }

        // a card of unknown identity is added at a uniformly random position (n = deck size before)
        private static void RandomInsert(Dictionary<int, double[]> rows, int n)
        {
            MapRows(rows, n, a =>
            {
                var r = new double[n + 1];
                for (int k = 0; k <= n; k++)
                {
                    double v = 0;
                    if (k < n) v += a[k] * (n - k) / (double)(n + 1);
                    if (k >= 1) v += a[k - 1] * k / (double)(n + 1);
                    r[k] = v;
                }
                return r;
            }, n + 1);
        }

        // a card is added at a known position
        private static void InsertAt(Dictionary<int, double[]> rows, int n, int pos)
        {
            MapRows(rows, n, a =>
            {
                var r = new double[n + 1];
                for (int k = 0; k < n; k++) r[k < pos ? k : k + 1] = a[k];
                return r;
            }, n + 1);
        }

        // the card at position p is taken out and the player saw where it was
        private static void RemoveObserved(Dictionary<int, double[]> rows, int n, int p)
        {
            if (n < 1) return;
            MapRows(rows, n, a =>
            {
                var r = new double[n - 1];
                for (int k = 0; k < n - 1; k++) r[k] = a[k < p ? k : k + 1];
                Normalize(r);
                return r;
            }, n - 1);
        }

        // a card of unknown position is taken out (any of the other positions equally likely)
        private static void RemoveUniform(Dictionary<int, double[]> rows, int n)
        {
            if (n < 2) { rows.Clear(); return; }
            MapRows(rows, n, a =>
            {
                var r = new double[n - 1];
                for (int k = 0; k < n - 1; k++) r[k] = a[k] * (n - 1 - k) / (double)(n - 1) + a[k + 1] * (k + 1) / (double)(n - 1);
                Normalize(r);
                return r;
            }, n - 1);
        }

        // compares my deck with the previous tick and keeps the overlay probabilities up to date
        private static void DeckEvents(List<int> now)
        {
            var rows = Overlay.Prob;
            if (prevIds == null) { prevIds = now; rows.Clear(); Overlay.DeckSize = now.Count; Overlay.DeckIds = now; DeckStats.StartMatch(now); return; }

            // a reveal / peek shows the deck as it was before this tick's changes (the chosen card leaves the deck afterwards)
            if (revealPending)
            {
                revealPending = false;
                rows.Clear();
                for (int i = 0; i < prevIds.Count; i++) rows[prevIds[i]] = OneHot(prevIds.Count, i);
                Write("OVERLAY reveal: the whole deck order is known now (" + prevIds.Count + " cards)");
                Overlay.Note("Order revealed: " + revealBy); Overlay.OrderInfo = true;
            }
            if (peekPending > 0)
            {
                for (int i = 0; i < peekPending && i < prevIds.Count; i++) rows[prevIds[i]] = OneHot(prevIds.Count, i);
                Write("OVERLAY peek: top " + peekPending + " cards are known: " + string.Join(", ", prevIds.Take(peekPending).Select(Nm)));
                Overlay.Note("Top " + peekPending + " cards seen: " + peekBy); Overlay.OrderInfo = true;
                peekPending = 0;
            }

            var cause = RecentCause();
            bool mine = cause != null && cause.Player == localId;
            bool mulligan = cause != null && cause.Type == "Mulligan";
            string causeText = cause == null ? "no cause" : (cause.Type + " " + cause.Player + " " + cause.Name);

            var removed = prevIds.Where(x => !now.Contains(x)).OrderByDescending(x => prevIds.IndexOf(x)).ToList();
            var added = now.Where(x => !prevIds.Contains(x)).ToList();
            var commonOld = prevIds.Where(now.Contains).ToList();
            var commonNew = now.Where(prevIds.Contains).ToList();
            int n = prevIds.Count; // deck size while the bookkeeping is applied step by step

            foreach (var r in removed)
            {
                int pi = prevIds.IndexOf(r);
                Write("DECK REMOVE " + Nm(r) + " (was at " + pi + ")");
                Mods.LeftDeck(r);
                double[] row;
                bool tracked = rows.TryGetValue(r, out row);
                rows.Remove(r);
                if (pi == 0) RemoveObserved(rows, n, 0);                          // a draw: everybody sees the top card
                else if (tracked) RemoveObserved(rows, n, ArgMax(row));           // a card I knew the place of
                else RemoveUniform(rows, n);
                n--;
            }

            bool reordered = !commonOld.SequenceEqual(commonNew);
            if (reordered && sortPendingTime < 0f)
            {
                int moved = 0;
                foreach (var c in commonNew)
                {
                    if (commonOld.Where(x => x != c).SequenceEqual(commonNew.Where(x => x != c))) { moved = c; break; }
                }
                if (moved != 0)
                {
                    int from = prevIds.IndexOf(moved), to = now.IndexOf(moved);
                    string where = to == 0 ? "TOP" : (to == now.Count - 1 ? "BOTTOM" : "MIDDLE");
                    Overlay.Note("Moved to " + where.ToLowerInvariant() + ": " + Nm(moved));
                    Mods.SetEdge(moved, to == 0 ? 1 : (to == now.Count - 1 ? -1 : 0));   // only top / bottom is shown in the list
                    if (cause != null && !mulligan)   // any effect that moved a single deck card
                    {
                        bool marine = cause.Template == 203244 || cause.Name.Contains("Imperial Marine");
                        int pending;
                        if (marine && mine && MarinePending.TryGetValue(moved, out pending) && pending > 0) MarinePending[moved] = pending - 1;   // counted when it was chosen
                        else Mods.Add(moved, Mods.Short(cause.Name), to < from ? 1 : -1, 0);
                    }
                    Write("DECK MOVE " + Nm(moved) + " from " + from + " to " + to + " " + where + " [" + causeText + "]");
                    double[] row;
                    bool tracked = rows.TryGetValue(moved, out row);
                    int bp = from == 0 ? 0 : (tracked ? ArgMax(row) : from);
                    rows.Remove(moved);
                    RemoveObserved(rows, n, bp);
                    int pos = to == 0 ? 0 : n - 1;
                    bool edge = to == 0 || to == now.Count - 1;
                    if (edge) InsertAt(rows, n - 1, pos); else RandomInsert(rows, n - 1);
                    rows[moved] = (mine && edge) ? OneHot(n, to) : Uniform(n);
                }
                else
                {
                    Overlay.Note("Order changed (unknown shuffle)");
                    Write("DECK REORDER " + string.Join(" > ", now.Select(x => Overlay.Names.ContainsKey(x) ? Overlay.Names[x] : "#" + x)) + " [" + causeText + "]");
                    // changed in a way the player was not necessarily shown: the known positions are gone
                    foreach (var key in rows.Keys.ToList()) rows[key] = Uniform(n);
                }
            }

            foreach (var a in added)
            {
                int to = now.IndexOf(a);
                // the client's own index of a created card is not reliable (the Guardian "to the top" arrived at 14/15): the card's text decides
                string forced = (!mulligan && cause != null) ? DeckPlace.Get(cause.Name, cause.Template) : null;
                if (forced == "top") to = 0; else if (forced == "bottom") to = now.Count - 1;
                string where = to == 0 ? "TOP" : (to == now.Count - 1 ? "BOTTOM" : "MIDDLE");
                string from;
                moveFrom.TryGetValue(a, out from);
                // a card that came back from my own reveal stack was shown to me, so I know what it is
                // known: my own effect, back from my reveal stack, or a card created in the match (it has no earlier zone)
                bool known = mine || from == null || from == localId + " RevealStack";
                bool knownBefore = Overlay.HasCard(a);
                Overlay.AddCard(a);
                if (!knownBefore) { if (!mulligan) Mods.Assimilated(a); }   // not in the starting deck
                else if (from != null && !from.EndsWith("RevealStack")) Mods.Returned(a, mulligan ? "MULLIGAN" : (cause != null ? Mods.Short(cause.Name) : "?"));   // drawn once and put back (a mulligan counts too)
                if (!mulligan) Mods.SetEdge(a, to == 0 ? 1 : (to == now.Count - 1 ? -1 : 0));
                if (!mulligan) Overlay.Note((mine ? "Added to deck " : "Opponent added ") + where.ToLowerInvariant() + ": " + Nm(a));
                Write("DECK INSERT " + Nm(a) + " at " + to + "/" + (now.Count - 1) + " " + where + " from " + (from ?? "?") + " [" + causeText + "]");
                bool edge = to == 0 || to == now.Count - 1;
                int pos = to == 0 ? 0 : n;
                if (mulligan || (known && !edge))
                {
                    RandomInsert(rows, n);                 // I know the card, not its place
                    rows[a] = Uniform(n + 1);
                }
                else if (known) { InsertAt(rows, n, pos); rows[a] = OneHot(n + 1, pos); }
                else if (edge) InsertAt(rows, n, pos);     // someone else's card at a known end of the deck
                else RandomInsert(rows, n);                // someone else's card somewhere inside
                n++;
            }

            if (mulligan && added.Count > 0) Overlay.Note("Mulligan: " + added.Count + " card(s) shuffled back, odds lowered");
            prevIds = now;

            // a sort by provision: the player knows his deck and the rule, so the order is known, except inside a group of
            // equal provision where the game's own order is not something he can work out
            if (sortPendingTime >= 0f && (reordered || Time.realtimeSinceStartup - sortPendingTime > 1.5f))
            {
                sortPendingTime = -1f;
                rows.Clear();
                int i = 0;
                while (i < now.Count)
                {
                    int p = provision.ContainsKey(now[i]) ? provision[now[i]] : -1;
                    int j = i;
                    while (j + 1 < now.Count && (provision.ContainsKey(now[j + 1]) ? provision[now[j + 1]] : -1) == p) j++;
                    for (int k = i; k <= j; k++)
                    {
                        var row = new double[now.Count];
                        for (int q = i; q <= j; q++) row[q] = 1.0 / (j - i + 1);
                        rows[now[k]] = row;
                    }
                    i = j + 1;
                }
                Overlay.Note("Sorted by provision: " + sortBy); Overlay.OrderInfo = true;
                Write("OVERLAY sort: order known by provision: " + string.Join(" > ", now.Select(x => (Overlay.Names.ContainsKey(x) ? Overlay.Names[x] : "#" + x) + "(" + (provision.ContainsKey(x) ? provision[x] : -1) + ")")));
            }

            foreach (var key in rows.Keys.ToList())
            {
                if (!now.Contains(key)) rows.Remove(key);
                else if (rows[key].Length != now.Count) rows[key] = Uniform(now.Count);
            }
            Overlay.DeckSize = now.Count;
            Overlay.DeckIds = now;
        }

        // the game's own history: card moves, plays, taps, ... in order
        private static void History(object controller)
        {
            var history = Get(controller, "BattleHistory");
            var entries = Get(history, "Entries");
            if (entries == null) return;
            int count = Int(Get(entries, "Count"));
            if (count < historyCount) { historyCount = 0; ProvTracker.Reset(); MatchHud.Reset(); }
            if (count == historyCount) return;
            var getItem = entries.GetType().GetMethod("get_Item");
            if (getItem == null) { Write("History: no get_Item on " + entries.GetType()); historyCount = count; return; }
            for (int i = historyCount; i < count; i++)
            {
                object entry = null;
                try { entry = getItem.Invoke(entries, new object[] { i }); } catch (Exception) { }
                Write("HIST " + i + " " + DescribeEntry(entry));
            }
            historyCount = count;
        }

        private static int tapDiag, spawnDiag;
        private static List<object> ItemsOf(object list)
        {
            var res = new List<object>();
            if (list == null) return res;
            var gc = list.GetType().GetProperty("Count"); var gi = list.GetType().GetMethod("get_Item");
            int c = gc != null ? Int(gc.GetValue(list)) : 0;
            for (int i = 0; i < c && i < 400 && gi != null; i++) res.Add(gi.Invoke(list, new object[] { i }));
            return res;
        }
        private static readonly HashSet<int> nodeDone = new HashSet<int>();
        private static string RuntimeClassName(object o)
        {
            try
            {
                var ob = o as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase;
                if (ob == null) return null;
                IntPtr cls = Il2CppInterop.Runtime.IL2CPP.il2cpp_object_get_class(ob.Pointer);
                return System.Runtime.InteropServices.Marshal.PtrToStringAnsi(Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_name(cls));
            }
            catch (Exception) { return null; }
        }
        // the wrapper type of a node is the base class; cast it to its real class so its own fields show
        private static object Downcast(object o, string cls)
        {
            try
            {
                var asm = GameAsm; if (asm == null || cls == null) return o;
                Type real = null;
                foreach (var t in asm.GetTypes()) if (t.Name == cls && t.IsAssignableFrom(t) && o.GetType().IsAssignableFrom(t)) { real = t; break; }
                if (real == null) return o;
                var m = o.GetType().GetMethod("TryCast").MakeGenericMethod(real);
                return m.Invoke(o, null) ?? o;
            }
            catch (Exception) { return o; }
        }
        // an ability is a graph of nodes; one of them probably says where a created card goes (top / bottom / random)
        private static void AbilityNodesDiag(object ability, int tpl)
        {
            if (!nodeDone.Add(tpl)) return;
            try
            {
                var nodes = ItemsOf(Get(ability, "Nodes"));
                Write("NODEDIAG ability of template " + tpl + ": " + nodes.Count + " nodes");
                int k = 0;
                foreach (var nd in nodes)
                {
                    string cls = RuntimeClassName(nd);
                    string line = "NODEDIAG " + tpl + " #" + k++ + " class=" + cls;
                    string lc = (cls ?? "").ToLowerInvariant();
                    bool interesting = lc.Contains("spawn") || lc.Contains("deck") || lc.Contains("insert") || lc.Contains("position") || lc.Contains("create") || lc.Contains("add") || lc.Contains("move") || lc.Contains("put") || lc.Contains("location");
                    if (interesting)
                    {
                        var real = Downcast(nd, cls);
                        line += " " + DumpProps(real);
                        // the values hide in the variables of the node: one level down
                        foreach (var pr in real.GetType().GetProperties(Decl))
                        {
                            try
                            {
                                if (pr.GetIndexParameters().Length != 0 || pr.Name.StartsWith("Native") || pr.Name.StartsWith("_") || pr.Name == "Ability" || pr.Name == "Inputs" || pr.Name == "Outputs") continue;
                                var v = pr.GetValue(real);
                                if (v == null) continue;
                                string tn = v.GetType().Name;
                                if (tn.EndsWith("Var") || tn.Contains("Var`") || tn.Contains("Enum") || tn.Contains("Position")) Write("NODEDIAG   " + tpl + " #" + (k - 1) + "." + pr.Name + " = " + DumpProps(v));
                            }
                            catch (Exception) { }
                        }
                    }
                    Write(line.Length > 1500 ? line.Substring(0, 1500) : line);
                }
            }
            catch (Exception ex) { Write("NODEDIAG failed " + ex.GetType().Name + " " + ex.Message); }
        }
        internal static Assembly GameAsm { get { return handlerType != null ? handlerType.Assembly : null; } }
        private static bool locDumped;
        // the card texts are localized: what does the LocalizationManager offer?
        private static void LocDiag()
        {
            try
            {
                foreach (var name in new[] { "Localization.LocalizationManager", "Modules.Localization.ILocalizationManager" })
                {
                    Type t = handlerType.Assembly.GetType(name);
                    if (t == null) { Write("LOCDIAG " + name + " not found"); continue; }
                    Write("LOCDIAG type " + name);
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (m.Name.StartsWith("Native") || m.Name.StartsWith("get_Native")) continue;
                        Write("LOCDIAG   " + (m.IsStatic ? "static " : "") + m.ReturnType.Name + " " + m.Name + "(" + string.Join(", ", m.GetParameters().Select(q => q.ParameterType.Name + " " + q.Name).ToArray()) + ")");
                    }
                    foreach (var pr in t.GetProperties(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                        Write("LOCDIAG   prop " + (pr.GetMethod != null && pr.GetMethod.IsStatic ? "static " : "") + pr.PropertyType.Name + " " + pr.Name);
                }
            }
            catch (Exception ex) { Write("LOCDIAG failed " + ex.GetType().Name + " " + ex.Message); }
        }

        // diagnostics helpers: the match's game objects
        public static object Handler() { return handler; }

        private static object CardManagerOfMatch()
        {
            object controller = handler != null ? Get(handler, "GameController") : null;
            return controller == null ? null : GetByTypeName(controller, "CardManager");
        }

        public static string MatchCardManagerPointer()
        {
            var cm = CardManagerOfMatch() as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase;
            return cm == null ? "null" : cm.Pointer.ToString();
        }

        public static List<object> AllCards()
        {
            var list = new List<object>();
            var all = Get(CardManagerOfMatch(), "AllCards") as System.Collections.IEnumerable;
            if (all == null) return list;
            foreach (var c in all) if (c != null) list.Add(c);
            return list;
        }

        // every property of an object: its value (simple types) or its type (objects), to find out where the game keeps something
        public static string DumpProps(object o)
        {
            if (o == null) return "null";
            var sb = new StringBuilder(o.GetType().Name + " {");
            int n = 0;
            for (Type t = o.GetType(); t != null && t != typeof(object) && n < 90; t = t.BaseType)
            {
                foreach (var p in t.GetProperties(Decl))
                {
                    if (p.Name.StartsWith("Native") || p.Name == "Pointer" || p.Name == "ObjectClass" || p.Name == "WasCollected" || p.GetIndexParameters().Length != 0) continue;
                    string v;
                    try
                    {
                        var pt = p.PropertyType;
                        object val = p.GetValue(o);
                        if (val == null) v = "null";
                        else if (pt.IsPrimitive || pt == typeof(string) || pt.IsEnum) v = Str(val);
                        else if (val.GetType().GetProperty("Count", Decl) != null) v = val.GetType().Name + "[" + Str(Get(val, "Count")) + "]";
                        else if (Get(val, "Id") != null && Get(val, "Template") != null) v = CardText(val);
                        else v = val.GetType().Name;
                    }
                    catch (Exception ex) { v = "(" + ex.GetType().Name + ")"; }
                    sb.Append(' ').Append(p.Name).Append('=').Append(v);
                    n++;
                }
            }
            return sb.Append(" }").ToString();
        }

        internal static string CardText(object card)
        {
            if (card == null) return "null";
            return "#" + Int(Get(card, "Id")) + ":" + Str(Get(Get(card, "Template"), "DebugName"));
        }

        private static void SetCause(string type, string player, object card)
        {
            int template = card == null ? 0 : Int(Get(Get(card, "Definition"), "TemplateId"));
            lastCause = new CauseInfo { Time = Time.realtimeSinceStartup, Type = type, Player = player, Template = template, Name = card == null ? "" : CardText(card) };
        }

        private static string DescribeEntry(object entry)
        {
            if (entry == null) return "null";
            string type = Str(Get(entry, "Type"));
            try
            {
                var ptr = ((Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)entry).Pointer;
                var t = FindType("GwentGameplay." + type + "HistoryEntry");
                object d = t != null ? Activator.CreateInstance(t, new object[] { ptr }) : entry;
                switch (type)
                {
                    case "CardMoved":
                        return type + " " + CardText(Get(d, "Card")) + " " + Str(Get(d, "From")) + " -> " + Str(Get(d, "To"));
                    case "CardPlayed":
                        {
                            var card = Get(d, "OriginalCard");
                            string player = Str(Get(d, "PlayerID"));
                            SetCause(type, player, card);
                            if (player == localId && revealSet.Contains(lastCause.Template)) { revealPending = true; revealBy = lastCause.Name; Write("OVERLAY reveal card played: " + lastCause.Name); }
                            if (player == localId && sortSet.Contains(lastCause.Template)) { sortPendingTime = Time.realtimeSinceStartup; sortBy = lastCause.Name; Write("OVERLAY sort card played: " + lastCause.Name); }
                            if (player != localId) ProvTracker.OnOppPlay(card, Str(Get(d, "From")));
                            int peekN;
                            if (player == localId && peekMap.TryGetValue(lastCause.Template, out peekN)) { peekPending = peekN; peekBy = lastCause.Name; Write("OVERLAY peek card played: " + lastCause.Name + " top " + peekN); }
                            return type + " " + player + " " + CardText(card) + " " + Str(Get(d, "From")) + " -> " + Str(Get(d, "To"));
                        }
                    case "CardSpawned":
                        {
                            var spawner = Get(d, "Spawner");
                            if (spawner != null) SetCause(type, Str(Get(Get(spawner, "Position"), "PlayerId")), spawner);
                            try { ProvTracker.OnSpawn(Int(Get(Get(d, "Spawned"), "Id")), Str(Get(d, "Position"))); } catch (Exception) { }
                            if (spawnDiag < 6 && spawner != null && Str(Get(d, "Position")).IndexOf("Location: Deck", StringComparison.Ordinal) >= 0)
                            {
                                spawnDiag++;
                                try
                                {
                                    Write("SPAWNDIAG entry " + DumpProps(d));
                                    Write("SPAWNDIAG spawner " + DumpProps(spawner));
                                    Write("SPAWNDIAG spawner.Template " + DumpProps(Get(spawner, "Template")));
                                    Write("SPAWNDIAG spawner.Ability " + DumpProps(Get(spawner, "Ability")));
                                    Write("SPAWNDIAG spawner.AbilityData " + DumpProps(Get(spawner, "AbilityData")));
                                    Write("SPAWNDIAG spawner.CardAbilities " + DumpProps(Get(spawner, "CardAbilities")));
                                    var ids = Get(Get(spawner, "Template"), "AbilityIds");
                                    if (ids != null) { var gc0 = ids.GetType().GetProperty("Count"); var gi0 = ids.GetType().GetMethod("get_Item"); int c0 = gc0 != null ? Int(gc0.GetValue(ids)) : 0; for (int k = 0; k < c0 && k < 4 && gi0 != null; k++) Write("SPAWNDIAG AbilityId " + k + " = " + Str(gi0.Invoke(ids, new object[] { k }))); }
                                    if (spawnDiag <= 4) AbilityNodesDiag(Get(spawner, "Ability"), Int(Get(Get(spawner, "Template"), "Id")));
                                    var main = Get(spawner, "MainAbility");
                                    Write("SPAWNDIAG MainAbility " + DumpProps(main));
                                    var abil = Get(spawner, "Abilities");
                                    if (abil != null)
                                    {
                                        var gc = abil.GetType().GetProperty("Count"); var gi = abil.GetType().GetMethod("get_Item");
                                        int cnt = gc != null ? Int(gc.GetValue(abil)) : 0;
                                        Write("SPAWNDIAG Abilities count " + cnt);
                                        for (int k = 0; k < cnt && k < 3 && gi != null; k++) Write("SPAWNDIAG ability " + k + " " + DumpProps(gi.Invoke(abil, new object[] { k })));
                                    }
                                }
                                catch (Exception ex) { Write("SPAWNDIAG failed " + ex.GetType().Name); }
                            }
                            return type + " " + CardText(Get(d, "Spawned")) + " by " + CardText(spawner) + " at " + Str(Get(d, "Position"));
                        }
                    case "CardTapped":
                        {
                            var card = Get(d, "Card");
                            string player = Str(Get(d, "PlayerId"));
                            SetCause(type, player, card);
                            if (player != localId) ProvTracker.OnOppTap(Int(Get(card, "Id")));
                            if (player == localId && lastCause != null && (lastCause.Template == 203244 || lastCause.Name.Contains("Imperial Marine"))) PickerDiag.OnMarineTap();
                            if (DebugLog && tapDiag++ < 8) { Write("TAPDIAG entry " + DumpProps(d)); Write("TAPDIAG card " + DumpProps(card)); }   // does the tap entry say which card was chosen?
                            return type + " " + player + " " + CardText(card);
                        }
                    case "CardTargeting":
                        {
                            var targets = Get(d, "Targets") as System.Collections.IEnumerable;
                            var source = Get(d, "Source");
                            string player = Str(Get(d, "PlayerID"));
                            SetCause(type, player, source);
                            return type + " " + player + " " + CardText(source) + " -> " + (targets == null ? "" : string.Join(",", targets.Cast<object>().Select(CardText)));
                        }
                    case "Mulligan":
                        SetCause(type, "", null);
                        return type + " out " + CardText(Get(d, "OutgoingCard")) + " in " + CardText(Get(d, "IncomingCard"));
                    case "RoundStarted": ProvTracker.RoundStarted(); return type;
                    case "PlayerPassed":
                        {
                            string pl = Str(Get(d, "PlayerId")); if (pl.Length == 0) pl = Str(Get(d, "PlayerID"));
                            ProvTracker.OnPass(pl);
                            if (DebugLog && tapDiag++ < 12) Write("PASSDIAG " + DumpProps(d));
                            return type + " " + pl;
                        }
                    case "RoundEnded":
                        ProvTracker.RoundEnded();
                        if (tapDiag++ < 12) Write("ROUNDENDDIAG " + DumpProps(d) + " info " + DumpProps(Get(d, "RoundInfo")));   // looking for the winner / scores
                        return type;
                    default:
                        return type + " " + Str(d);
                }
            }
            catch (Exception ex) { return type + " (describe failed: " + ex.GetType().Name + ")"; }
        }
    }

    // MMR (public: it is on the leaderboard) under the two names, and the point difference of the running round (my score - his score)
    internal static class MatchHud
    {
        public static bool ShowMmr = true, ShowDiff = true;
        public static int DX = -1, DY = -1;                       // position of the point difference (-1 = between the two names)
        private static readonly string[] name = { "", "" };       // 0 = me, 1 = opponent
        private static readonly int[] mmr = new int[2], rank = new int[2];
        private static int myScore = -1, oppScore = -1, scoreLogs;
        private static float lastFeed = -100f, nextFind;
        private static readonly RectTransform[] rects = new RectTransform[2];
        private static readonly Canvas[] canv = new Canvas[2];
        private static readonly string[] foundText = { null, null };
        private static bool dragging; private static Vector2 dragOff;
        private static Type tmpType, uiTextType; private static bool typesTried;
        private static int infoLogs;

        // called from the snapshot for each player
        public static void Feed(object pl, bool mine)
        {
            try
            {
                int k = mine ? 0 : 1;
                lastFeed = Time.realtimeSinceStartup;
                object info = Probe.Get(pl, "Info");
                if (info != null)
                {
                    string nm = Probe.Str(Probe.Get(info, "Name"));
                    int mm = Probe.Int(Probe.Get(info, "MMR")), rk = Probe.Int(Probe.Get(info, "Rank"));
                    if (nm != name[k] || mm != mmr[k] || rk != rank[k])
                    {
                        if (nm != name[k]) { rects[k] = null; canv[k] = null; foundText[k] = null; nextFind = 0f; }
                        name[k] = nm; mmr[k] = mm; rank[k] = rk;
                        if (infoLogs++ < 12) Probe.Write("HUD player " + (mine ? "me" : "opponent") + " name '" + nm + "' MMR " + mm + " rank " + rk);
                    }
                }
                if (mine)
                {
                    object a = Probe.Get(pl, "CurrentScore"), b = Probe.Get(pl, "OpponentScore");
                    int ms = a == null ? -1 : Probe.Int(a), os = b == null ? -1 : Probe.Int(b);
                    if ((ms != myScore || os != oppScore) && scoreLogs++ < 60) Probe.Write("HUD score me " + ms + " opponent " + os);
                    myScore = ms; oppScore = os;
                }
            }
            catch (Exception) { }
        }

        public static void Reset() { myScore = -1; oppScore = -1; rects[0] = rects[1] = null; canv[0] = canv[1] = null; foundText[0] = foundText[1] = null; nextFind = 0f; name[0] = name[1] = ""; }

        private static string Plain(string s)
        {
            if (s == null) return "";
            return System.Text.RegularExpressions.Regex.Replace(s, "<[^>]+>", "").Trim();
        }

        // look for the game's own text of a player name (TextMeshPro or the old uGUI Text), to put the MMR right under it
        private static void Find()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextFind) return;
            nextFind = now + 2f;
            if (rects[0] != null && rects[1] != null) return;
            if (!typesTried)
            {
                typesTried = true;
                try { try { System.Reflection.Assembly.Load("Unity.TextMeshPro"); } catch (Exception) { } try { System.Reflection.Assembly.Load("UnityEngine.UI"); } catch (Exception) { } }
                catch (Exception) { }
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        if (tmpType == null) tmpType = asm.GetType("TMPro.TMP_Text");
                        if (uiTextType == null) uiTextType = asm.GetType("UnityEngine.UI.Text");
                    }
                    catch (Exception) { }
                }
                Probe.Write("HUD text types: TMP " + (tmpType != null) + " uGUI " + (uiTextType != null));
            }
            foreach (var t in new[] { tmpType, uiTextType })
            {
                if (t == null) continue;
                try
                {
                    var objs = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.From(t));
                    if (objs == null) continue;
                    foreach (var o in objs)
                    {
                        if (o == null) continue;
                        string text = Plain(Probe.Str(Probe.Get(o, "text")));
                        if (text.Length == 0) continue;
                        object act = Probe.Get(o, "isActiveAndEnabled");
                        if (act != null && act.ToString() == "False") continue;
                        for (int k = 0; k < 2; k++)
                        {
                            if (rects[k] != null || name[k].Length == 0) continue;
                            if (!string.Equals(text, name[k], StringComparison.OrdinalIgnoreCase)) continue;
                            var rt = Probe.Get(o, "rectTransform") as RectTransform;
                            if (rt == null) continue;
                            rects[k] = rt; canv[k] = Probe.Get(o, "canvas") as Canvas; foundText[k] = text;
                            Probe.Write("HUD name label found for " + (k == 0 ? "me" : "opponent") + ": " + t.Name + " '" + text + "' canvas " + (canv[k] != null ? canv[k].renderMode.ToString() : "?"));
                        }
                    }
                }
                catch (Exception ex) { if (infoLogs++ < 12) Probe.Write("HUD find error " + ex.GetType().Name + " " + ex.Message); }
            }
        }

        // screen position (IMGUI coordinates) of the bottom centre of the name label
        private static bool Under(int k, out Vector2 below)
        {
            below = Vector2.zero;
            try
            {
                var rt = rects[k];
                if (rt == null) return false;
                var rc = rt.rect;
                Vector3 w = rt.TransformPoint(new Vector3(rc.center.x, rc.yMin, 0f));
                var cv = canv[k];
                Vector3 sp;
                if (cv == null || cv.renderMode == RenderMode.ScreenSpaceOverlay) sp = w;
                else
                {
                    Camera cam = cv.worldCamera != null ? cv.worldCamera : Camera.main;
                    if (cam == null) return false;
                    sp = cam.WorldToScreenPoint(w);
                    if (sp.z < 0f) return false;
                }
                if (sp.x < -50f || sp.x > Screen.width + 50f || sp.y < -50f || sp.y > Screen.height + 50f) { rects[k] = null; return false; }   // moved off screen / stale
                below = new Vector2(sp.x, Screen.height - sp.y);
                return true;
            }
            catch (Exception) { rects[k] = null; return false; }
        }

        private static string MmrText(int k)
        {
            if (mmr[k] <= 0 && rank[k] <= 0) return null;
            if (mmr[k] > 0 && rank[k] > 0) return "MMR " + mmr[k] + "  ·  Rank " + rank[k];
            return mmr[k] > 0 ? "MMR " + mmr[k] : "Rank " + rank[k];
        }

        public static void Draw()
        {
            if (Time.realtimeSinceStartup - lastFeed > 3f) return;   // only while a match is running
            if (!ShowMmr && !ShowDiff) return;
            Find();
            float s = Math.Max(0.7f, Screen.height / 1080f);
            int fs = Math.Max(9, (int)Math.Round(15 * s));
            var p = new Vector2[2];
            bool[] ok = new bool[2];
            for (int k = 0; k < 2; k++) ok[k] = Under(k, out p[k]);
            if (!ok[0]) p[0] = new Vector2(Screen.width * 0.09f, Screen.height * 0.80f);   // fallback: left side, bottom
            if (!ok[1]) p[1] = new Vector2(Screen.width * 0.09f, Screen.height * 0.12f);   // fallback: left side, top
            if (ShowMmr)
            {
                for (int k = 0; k < 2; k++)
                {
                    string t = MmrText(k);
                    if (t == null) continue;
                    float w = t.Length * fs * 0.6f + 14f * s, h = fs * 1.5f;
                    var r = new Rect(p[k].x - w / 2f, p[k].y + 2f * s, w, h);
                    Ui.Box(r, new Color(0.05f, 0.05f, 0.07f, 0.72f));
                    Ui.Label(r, t, new Color(1f, 0.88f, 0.55f), TextAnchor.MiddleCenter, fs, true, true);
                }
            }
            if (ShowDiff && myScore >= 0 && oppScore >= 0)
            {
                int d = myScore - oppScore;
                string t = d > 0 ? "+" + d : d.ToString();
                Color c = d > 0 ? new Color(0.35f, 1f, 0.4f) : d < 0 ? new Color(1f, 0.35f, 0.35f) : new Color(0.85f, 0.85f, 0.85f);
                int dfs = (int)Math.Round(fs * 1.9f);
                float w = Math.Max(3, t.Length) * dfs * 0.62f + 16f * s, h = dfs * 1.45f;
                float cx = (p[0].x + p[1].x) / 2f, cy = (p[0].y + p[1].y) / 2f;
                var r = DX >= 0 ? new Rect(DX, DY, w, h) : new Rect(cx - w / 2f, cy - h / 2f, w, h);
                var mp = new Vector2(Ui.Mx, Ui.My);
                if (Ui.Down && r.Contains(mp)) { dragging = true; dragOff = new Vector2(mp.x - r.x, mp.y - r.y); }
                else if (dragging && Ui.Held) { DX = (int)(mp.x - dragOff.x); DY = (int)(mp.y - dragOff.y); r.x = DX; r.y = DY; }
                if (dragging && Ui.Up) { dragging = false; Probe.SaveConfig(); }
                Ui.Box(r, new Color(0.05f, 0.05f, 0.07f, 0.72f), true);
                Ui.Label(r, t, c, TextAnchor.MiddleCenter, dfs, true, true);
            }
        }
    }

    // Opponent provision tracker: how much provision the opponent played FROM HIS HAND in each round (public information only)
    internal static class ProvTracker
    {
        public static bool Show = true;
        public static int Size = 100, Alpha = 85;
        public static int PX = -1, PY = -1;     // top left corner of the group; -1 = centered at the top
        private static int round;
        private static readonly int[] prov = new int[4], gold = new int[4], bronze = new int[4], leaderUse = new int[4];
        private static readonly int[] goldP = new int[4], bronzeP = new int[4], fProv = new int[4], fGold = new int[4], fBronze = new int[4];   // base provision per tier; f* = cards that were put into his hand (not in his deck)
        private static readonly HashSet<int> foreign = new HashSet<int>();
        private struct PlayRec { public int Id, Prov; public bool Gold, Summoned; }   // Summoned: it came out of his deck by an effect (shown under the card that played before it)
        private static readonly List<PlayRec>[] plays = { new List<PlayRec>(), new List<PlayRec>(), new List<PlayRec>(), new List<PlayRec>() };   // what he played in each round, from his own deck, in order
        private static readonly bool[] pinned = new bool[4];
        private static readonly bool[] passed = new bool[4], frozen = new bool[4], ended = new bool[4];
        private static readonly int[] startMy = new int[5], startOpp = new int[5];   // crowns at the start of each round (a round won = a crown)
        public static void RoundEnded() { ended[Math.Max(1, Math.Min(3, round))] = true; }
        // result of round r from the opponent's point of view, "" while unknown
        private static string Result(int r)
        {
            int em, eo;
            if (r < round) { em = startMy[r + 1]; eo = startOpp[r + 1]; }
            else if (ended[r]) { em = DeckStats.MyCrowns; eo = DeckStats.OppCrowns; }
            else return "";
            int dm = em - startMy[r], dO = eo - startOpp[r];
            return dO > 0 && dm <= 0 ? "Win" : dm > 0 && dO <= 0 ? "Loss" : dO > 0 && dm > 0 ? "Draw" : "";
        }
        private static readonly int[] handLast = new int[4];
        private static readonly HashSet<int> handSet = new HashSet<int>();   // cards in his hand (the size of the hand is public)
        public static void HandBegin() { handSet.Clear(); }
        public static void HandTick(int id) { handSet.Add(id); }
        public static void OnPass(string player) { if (player.Length > 0 && player != Probe.LocalId) { int r = Math.Max(1, Math.Min(3, round)); passed[r] = true; if (!frozen[r]) { frozen[r] = true; handLast[r] = handSet.Count; } } }   // the hand size at the moment he passed
        private static int leaderProv = -1, oppLeaderId = -1;
        private static string leaderName = "";
        private static float lastLeaderTap = -100f;
        private static Rect group;
        private static int hoverList;
        private static bool dragging;
        private static Vector2 dragOff;
        private static readonly HashSet<string> logged = new HashSet<string>();

        public static void Reset()
        {
            round = 0; for (int i = 0; i < 4; i++) { rTpl[i].Clear(); rUse[i].Clear(); } oppLeaderTpl = 0; leaderProv = -1; leaderName = ""; oppLeaderId = -1; lastLeaderTap = -100f;
            foreign.Clear(); for (int i = 0; i < 4; i++) { plays[i].Clear(); pinned[i] = false; passed[i] = false; frozen[i] = false; ended[i] = false; handLast[i] = 0; }
            for (int i = 0; i < 4; i++) prov[i] = gold[i] = bronze[i] = leaderUse[i] = goldP[i] = bronzeP[i] = fProv[i] = fGold[i] = fBronze[i] = 0;
        }
        public static void RoundStarted() { if (round < 3) round++; startMy[round] = DeckStats.MyCrowns; startOpp[round] = DeckStats.OppCrowns;
            rTpl[round].Clear(); rUse[round].Clear(); rTpl[round].Add(oppLeaderTpl); rUse[round].Add(0); lastLeaderTap = -100f; Probe.Write("PROV round " + round + " started"); }

        private static int oppLeaderTpl;
        private static readonly List<int>[] rTpl = { new List<int>(), new List<int>(), new List<int>(), new List<int>() };   // leaders he had in each round (a card can replace the leader)
        private static readonly List<int>[] rUse = { new List<int>(), new List<int>(), new List<int>(), new List<int>() };   // uses of each of them in that round                          // the leader he had in each round (it can be replaced by a card effect)
        private static readonly Dictionary<int, Texture2D> iconCopies = new Dictionary<int, Texture2D>();   // our own copies: the game swaps / unloads the sprite when the leader is spent
        private static readonly HashSet<int> iconMiss = new HashSet<int>();
        private static readonly HashSet<string> iconTried = new HashSet<string>();
        private static readonly Dictionary<int, float> iconTry = new Dictionary<int, float>();

        // the game's own ability icon of a leader: sprite "ui_icon_ability_<faction>_small_<n>_<TemplateId>", copied once into our own texture
        private static bool inCurse;
        private static Texture2D IconFor(int tpl)
        {
            if (tpl == 0) return null;
            Texture2D t;
            if (iconCopies.TryGetValue(tpl, out t) && t != null) return t;
            float next;
            if (iconTry.TryGetValue(tpl, out next) && Time.realtimeSinceStartup < next) return null;
            iconTry[tpl] = Time.realtimeSinceStartup + 4f;
            try
            {
                foreach (var sp in Resources.FindObjectsOfTypeAll<Sprite>())
                {
                    if (sp == null) continue;
                    string nm = sp.name;
                    if (!nm.StartsWith("ui_icon_ability_", StringComparison.Ordinal) || !nm.Contains("_small_") || !nm.Contains("_" + tpl))
                    {
                        // diagnostics / looser fallback: any sprite of an ability icon that carries the template id
                        if (nm.Contains("_" + tpl) && nm.IndexOf("ability", StringComparison.OrdinalIgnoreCase) >= 0 && !iconTried.Contains(nm)) { iconTried.Add(nm); Probe.Write("PROV leader icon candidate " + nm); }
                        continue;
                    }
                    var atlas = sp.texture;
                    var uv = sp.uv;   // normalized; the atlas is a down-scaled variant (var-0.50), so textureRect does not fit
                    float x0 = 1e9f, y0 = 1e9f, x1 = -1e9f, y1 = -1e9f;
                    for (int i = 0; i < uv.Length; i++) { x0 = Math.Min(x0, uv[i].x); x1 = Math.Max(x1, uv[i].x); y0 = Math.Min(y0, uv[i].y); y1 = Math.Max(y1, uv[i].y); }
                    int aw = atlas.width, ah = atlas.height;
                    int cw = Math.Max(2, (int)Math.Round((x1 - x0) * aw)), ch = Math.Max(2, (int)Math.Round((y1 - y0) * ah));
                    var rt = RenderTexture.GetTemporary(aw, ah, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                    var prev = RenderTexture.active;
                    Graphics.Blit(atlas, rt);
                    RenderTexture.active = rt;
                    var copy = new Texture2D(cw, ch, TextureFormat.RGBA32, false);
                    copy.ReadPixels(new Rect(x0 * aw, y0 * ah, cw, ch), 0, 0);
                    copy.Apply();
                    copy.hideFlags = HideFlags.HideAndDontSave; copy.filterMode = FilterMode.Bilinear;
                    RenderTexture.active = prev;
                    RenderTexture.ReleaseTemporary(rt);
                    iconCopies[tpl] = copy;
                    Probe.Write("PROV leader icon copied " + nm + " " + cw + "x" + ch);
                    return copy;
                }
            }
            catch (Exception ex) { Probe.Write("PROV leader icon failed: " + ex.GetType().Name + " " + ex.Message); }
            // the "Curse of ..." leaders (Renfri) all look the same: borrow the icon of whichever curse is loaded
            if (!inCurse && tpl >= 203170 && tpl <= 203185)
            {
                inCurse = true;
                try { for (int t2 = 203176; t2 >= 203172; t2--) { if (t2 == tpl) continue; var c = IconFor(t2); if (c != null) { iconCopies[tpl] = c; Probe.Write("PROV leader icon of template " + tpl + " borrowed from " + t2); return c; } } }
                finally { inCurse = false; }
            }
            if (iconMiss.Add(tpl))
            {
                Probe.Write("PROV leader icon for template " + tpl + " is not loaded (will keep trying)");
                try
                {
                    // what is loaded around it? (the numbers of the neighbouring curses / neutral icons)
                    int shown = 0, abil = 0;
                    var sb = new System.Text.StringBuilder();
                    foreach (var sp in Resources.FindObjectsOfTypeAll<Sprite>())
                    {
                        if (sp == null) continue;
                        string nm = sp.name;
                        if (nm.IndexOf("ability", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        abil++;
                        if (shown < 60 && (nm.Contains("_neu_") || nm.Contains("_203") )) { sb.Append(nm).Append(" | "); shown++; }
                    }
                    Probe.Write("PROV ability sprites loaded: " + abil + " ; neutral/203xxx: " + sb);
                }
                catch (Exception) { }
            }
            return null;
        }
        public static void SeeLeader(bool mine, int id, string name, int provision, object card)
        {
            if (!mine)
            {
                int tpl = 0;
                try { tpl = Probe.Int(Probe.Get(Probe.Get(card, "Definition"), "TemplateId")); } catch (Exception) { }
                if (leaderName != name)
                {
                    if (leaderName.Length > 0)
                    {
                        Probe.Write("PROV opponent leader changed: " + leaderName + " -> " + name + " (#" + id + ")");
                        if (round >= 1) { rTpl[round].Add(tpl); rUse[round].Add(0); }   // the new leader gets its own counter in this round
                    }
                    else leaderProv = provision;   // the budget belongs to the leader of the deck: a replaced leader does not change it
                    leaderName = name; oppLeaderId = id;
                }
                oppLeaderTpl = tpl;
            }
            if (!logged.Add((mine ? "MY" : "OPP") + name)) return;
            try { Probe.Write("LEADERPROV " + (mine ? "MY " : "OPP ") + "#" + id + " " + name + " Provision=" + provision + " template " + Probe.DumpProps(Probe.Get(card, "Template"))); } catch (Exception) { }
        }

        // a card was created straight into his hand (e.g. handed to him by an effect): it is not part of his deck budget
        public static void OnSpawn(int id, string position)
        {
            if (round == 0) return;   // the match set-up spawns his whole deck into the Deck zone ("by null"): that is not a created card
            if (position == null || (position.IndexOf("Location: Hand", StringComparison.Ordinal) < 0 && position.IndexOf("Location: Deck", StringComparison.Ordinal) < 0)) return;
            if (position.IndexOf("PlayerId: " + Probe.LocalId, StringComparison.Ordinal) >= 0) return;
            foreign.Add(id);
        }

        // a card of his came out of his deck straight onto the board (or onto the play stack): an effect summoned it, it still comes from his deck
        public static void OnOppDeckMove(int id, string to)
        {
            if (round == 0) return;
            string loc = to.Substring(to.IndexOf(' ') + 1);
            if (loc != "Melee" && loc != "Ranged" && loc != "Siege" && loc != "PlayStack") return;
            int r = Math.Max(1, Math.Min(3, round));
            int p; Overlay.Prov.TryGetValue(id, out p);
            bool g; Overlay.Gold.TryGetValue(id, out g);
            if (foreign.Contains(id)) { if (p > 0) { fProv[r] += p; if (g) fGold[r]++; else fBronze[r]++; } Probe.Write("PROV R" + r + " foreign (from deck) +" + p + " " + Probe.CardName(id)); return; }
            prov[r] += p;
            if (g) { gold[r]++; goldP[r] += p; } else { bronze[r]++; bronzeP[r] += p; }
            plays[r].Add(new PlayRec { Id = id, Prov = p, Gold = g, Summoned = true });
            Probe.Write("PROV R" + r + " +" + p + " = " + prov[r] + " (from deck to " + loc + ") " + Probe.CardName(id));
        }

        // every tap of the leader card is one use of its ability (one charge)
        public static void OnOppTap(int cardId)
        {
            if (cardId != oppLeaderId || oppLeaderId < 0) return;
            int r = Math.Max(1, Math.Min(3, round));
            leaderUse[r]++;
            if (rUse[r].Count > 0) rUse[r][rUse[r].Count - 1]++;
            Probe.Write("PROV leader ability used in R" + r + " (" + leaderUse[r] + "x)");
        }

        // a card of the opponent was played; only cards that come straight from his hand cost provision
        public static void OnOppPlay(object card, string from)
        {
            if (card == null || from == null || from.IndexOf("Location: Hand", StringComparison.Ordinal) < 0) return;
            int r = Math.Max(1, Math.Min(3, round));
            var tpl = Probe.Get(card, "Template");
            int p = Probe.Int(Probe.Get(tpl, "Provision"));
            string type = Probe.Str(Probe.Get(tpl, "Type")), tier = Probe.Str(Probe.Get(tpl, "Tier"));
            bool g = tier == "Gold" || tier == "Silver";
            if (foreign.Contains(Probe.Int(Probe.Get(card, "Id"))))
            {
                if (p > 0) { fProv[r] += p; if (g) fGold[r]++; else fBronze[r]++; }
                Probe.Write("PROV R" + r + " foreign +" + p + " " + Probe.CardText(card));
                return;
            }
            prov[r] += p;
            if (g) { gold[r]++; goldP[r] += p; } else { bronze[r]++; bronzeP[r] += p; }
            plays[r].Add(new PlayRec { Id = Probe.Int(Probe.Get(card, "Id")), Prov = p, Gold = g });
            Probe.Write("PROV R" + r + " +" + p + " = " + prov[r] + " (" + type + " " + tier + ") " + Probe.CardText(card));
        }

        private static Texture2D cardRing, cardFill;
        // a small card: rounded border with a diamond (ring) and a shaded body (fill); both white so they can be tinted
        private static void MakeCardTex()
        {
            const int w = 36, h = 50;
            cardRing = new Texture2D(w, h, TextureFormat.RGBA32, false); cardFill = new Texture2D(w, h, TextureFormat.RGBA32, false);
            float R = 6f;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float px = Math.Abs(x + 0.5f - w / 2f) - (w / 2f - R), py = Math.Abs(y + 0.5f - h / 2f) - (h / 2f - R);
                    float d = (float)Math.Sqrt(Math.Max(px, 0f) * Math.Max(px, 0f) + Math.Max(py, 0f) * Math.Max(py, 0f)) + Math.Min(Math.Max(px, py), 0f) - R;   // < 0 inside
                    float outer = Math.Max(0f, Math.Min(1f, 0.5f - d));
                    float inner = Math.Max(0f, Math.Min(1f, 0.5f - (d + 3.2f)));
                    float ring = Math.Max(0f, outer - inner);
                    float dm = Math.Abs(x + 0.5f - w / 2f) / 7f + Math.Abs(y + 0.5f - h / 2f) / 10f;   // diamond in the middle
                    float dia = Math.Max(0f, Math.Min(1f, (1f - dm) * 6f));
                    float a = Math.Max(ring, dia * inner);
                    cardRing.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                    float shade = 0.28f + 0.3f * (y / (float)h);
                    cardFill.SetPixel(x, y, new Color(shade, shade, shade, inner));
                }
            foreach (var t in new[] { cardRing, cardFill }) { t.Apply(); t.hideFlags = HideFlags.HideAndDontSave; t.filterMode = FilterMode.Bilinear; }
        }
        private static void CardIcon(float x, float y, float h, Color c)
        {
            if (cardRing == null) MakeCardTex();
            var r = new Rect(x, y, h * 0.72f, h);
            Ui.Pic(r, cardFill, new Rect(0f, 0f, 1f, 1f), new Color(c.r, c.g, c.b, c.a));
            Ui.Pic(r, cardRing, new Rect(0f, 0f, 1f, 1f), c);
        }

        private static Texture2D leaderTex;
        // leader icon: a hand-like block holding a fan of three cards (drawn in code, white so it can be tinted)
        private static Texture2D LeaderTex()
        {
            if (leaderTex != null) return leaderTex;
            const int n = 48;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    bool on = false;
                    float cx = 24f, cy = 12f;                                  // pivot of the fan = the hand
                    for (int k = -1; k <= 1 && !on; k++)
                    {
                        float a = k * 0.42f, ca = (float)Math.Cos(a), sa = (float)Math.Sin(a);
                        float dx = x - cx, dy = y - cy;
                        float u = dx * ca + dy * sa, v = -dx * sa + dy * ca;   // rotate into the card's own frame
                        if (Math.Abs(u) <= 6.5f && v >= 4f && v <= 34f) on = true;
                    }
                    bool hand = y >= 2 && y <= 15 && Math.Abs(x - 24f) <= 9f - (y > 12 ? (y - 12) * 1.2f : 0f);
                    bool gap = false;
                    for (int k = -1; k <= 1; k += 2)                           // thin dark seams between the cards
                    {
                        float a = k * 0.21f, ca = (float)Math.Cos(a), sa = (float)Math.Sin(a);
                        float dx = x - cx, dy = y - cy;
                        float u = dx * ca + dy * sa, v = -dx * sa + dy * ca;
                        if (Math.Abs(u) <= 0.8f && v >= 8f) gap = true;
                    }
                    t.SetPixel(x, y, (on || hand) && !gap ? Color.white : new Color(0, 0, 0, 0));
                }
            t.Apply(); t.hideFlags = HideFlags.HideAndDontSave; t.filterMode = FilterMode.Bilinear;
            return leaderTex = t;
        }

        // green -> yellow -> orange -> red
        private static Color Gradient(float f, float a)
        {
            f = Math.Max(0f, Math.Min(1f, f));
            Color c0 = new Color(0.25f, 0.85f, 0.3f), c1 = new Color(0.98f, 0.9f, 0.2f), c2 = new Color(1f, 0.55f, 0.12f), c3 = new Color(0.95f, 0.2f, 0.18f);
            Color c = f < 1f / 3f ? Color.Lerp(c0, c1, f * 3f) : f < 2f / 3f ? Color.Lerp(c1, c2, (f - 1f / 3f) * 3f) : Color.Lerp(c2, c3, (f - 2f / 3f) * 3f);
            c.a = a;
            return c;
        }

        public static void Draw()
        {
            if (!Show || round == 0) return;
            float s = Size / 100f, al = Alpha / 100f;
            float bw = 240f * s, bh = 112f * s, gap = 6f * s;
            int fs = Math.Max(8, (int)Math.Round(14 * s));
            int total = 150 + (leaderProv >= 1 && leaderProv <= 30 ? leaderProv : 15);
            if (!frozen[Math.Max(1, Math.Min(3, round))]) handLast[Math.Max(1, Math.Min(3, round))] = handSet.Count;
            float gw = bw * round + gap * (round - 1);
            float x0 = PX >= 0 ? PX : (Screen.width - gw) / 2f, y0 = PY >= 0 ? PY : 4f;
            group = new Rect(x0, y0, gw, bh);
            var mp = new Vector2(Ui.Mx, Ui.My);
            bool onPlus = false;
            for (int rr = 1; rr <= round; rr++)
            {
                var pr = new Rect(x0 + (rr - 1) * (bw + gap) + bw - 22 * s, y0 + 4 * s, 16 * s, 16 * s);
                if (pr.Contains(mp)) { onPlus = true; if (Ui.Down) pinned[rr] = !pinned[rr]; }
            }
            if (Ui.Down && !onPlus && group.Contains(mp)) { dragging = true; dragOff = new Vector2(mp.x - x0, mp.y - y0); }
            else if (dragging && Ui.Held) { PX = (int)(mp.x - dragOff.x); PY = (int)(mp.y - dragOff.y); x0 = PX; y0 = PY; }
            if (dragging && Ui.Up) { dragging = false; Probe.SaveConfig(); }
            var bg = new Color(0.06f, 0.06f, 0.08f, 0.85f * al);
            var gc = new Color(1f, 0.82f, 0.25f, al); var bc = new Color(0.85f, 0.55f, 0.3f, al);
            var roundCol = new[] { Color.white, new Color(0.25f, 0.78f, 0.3f, al), new Color(1f, 0.55f, 0.15f, al), new Color(0.4f, 0.68f, 1f, al) };
            var dark = new Color(0.05f, 0.05f, 0.05f, 1f);
            int fsm = Math.Max(7, fs - 3);
            for (int r = 1; r <= round; r++)
            {
                float x = x0 + (r - 1) * (bw + gap);
                Ui.Box(new Rect(x, y0, bw, bh), bg, true);
                float lx = x + 6 * s, labW = 26 * s, totW = 40 * s;
                float bx = lx + labW, bwid = bw - 12 * s - labW - totW;

                // thin bar: what R1..Rr together spent, % of the whole provision, green -> red
                int spent = 0; for (int j = 1; j <= r; j++) spent += prov[j];
                {
                    float f = spent / (float)total;
                    float ty = y0 + bh * 0.04f, th = bh * 0.15f;
                    Ui.Box(new Rect(bx, ty + th * 0.25f, bwid, th * 0.5f), new Color(1f, 1f, 1f, 0.18f * al));
                    Ui.Box(new Rect(bx, ty + th * 0.25f, bwid * Math.Min(1f, f), th * 0.5f), Gradient(f, al));
                    float fillW = bwid * Math.Min(1f, f), lw = Math.Max(fillW, 34 * s);
                    Ui.Label(new Rect(bx + fillW / 2f - lw / 2f + Math.Max(0f, (lw - fillW) / 2f), ty, lw, th), (int)Math.Round(100f * f) + "%", new Color(1f, 1f, 1f, al), TextAnchor.MiddleCenter, fsm, true, true);   // the percent sits in the middle of the filled part
                }

                // main bar: every round in its own color, the rest grey
                float my = y0 + bh * 0.2f, mh = bh * 0.25f;
                Ui.Label(new Rect(lx, my, labW, mh), "R" + r, new Color(1f, 1f, 1f, al), TextAnchor.MiddleLeft, fs, true, false);
                Ui.Box(new Rect(bx, my, bwid, mh), new Color(0.5f, 0.5f, 0.52f, 0.9f * al));
                var green = new Color(0.06f, 0.42f, 0.18f, al); var black = new Color(0f, 0f, 0f, 1f); var white = new Color(1f, 1f, 1f, al);
                float sx = bx;
                float[] edges = new float[4]; float[] widths = new float[4];
                for (int j = 1; j <= r; j++)
                {
                    float w = bwid * Math.Min(1f, prov[j] / (float)total);
                    widths[j] = w;
                    if (w > 0f) Ui.Box(new Rect(sx, my, w, mh), green);
                    if (j < r || prov[j] > 0) Ui.Box(new Rect(sx + w - 1f, my, 2f, mh), black);   // black line between the rounds
                    sx += w;
                }
                sx = bx;
                for (int j = 1; j <= r; j++)
                {
                    float w = widths[j];
                    if (prov[j] > 0)
                    {
                        string txt = w > 80 * s && fProv[j] > 0 ? prov[j] + "(+" + fProv[j] + ")" : prov[j].ToString();
                        if (r >= 2) txt = (w > 64 * s ? "(R" + j + ") " : w > 42 * s ? "R" + j + " " : "") + txt;   // which round used it
                        float lw = Math.Max(w, 24 * s);
                        Ui.Label(new Rect(sx + w / 2f - lw / 2f, my, lw, mh), txt, white, TextAnchor.MiddleCenter, fsm, true, true);
                    }
                    sx += w;
                }
                if (total - spent > 0) Ui.Label(new Rect(sx, my, bx + bwid - sx, mh), (total - spent).ToString(), dark, TextAnchor.MiddleCenter, fsm, true, false);
                Ui.Label(new Rect(bx + bwid + 3 * s, my, totW, mh), "(" + total + ")", new Color(1f, 1f, 1f, al), TextAnchor.MiddleLeft, fsm, true, false);

                // gold, bronze, leader
                float iy = y0 + bh * 0.5f, ih = bh * 0.25f;
                float cw = (bw - 12 * s) / 3f, cx = x + 6 * s;
                if (r == round && rTpl[r].Count > 0 && rTpl[r][0] == 0 && oppLeaderTpl != 0) rTpl[r][0] = oppLeaderTpl;
                for (int k = 0; k < 3; k++)
                {
                    float colw = cw * (k < 2 ? 0.8f : 1.4f);
                    if (k < 2)
                    {
                        bool gk = k == 0;
                        Color c = gk ? gc : bc;
                        int n = gk ? gold[r] : bronze[r], f = gk ? fGold[r] : fBronze[r];
                        CardIcon(cx, iy + 1, ih - 2, c);
                        Ui.Label(new Rect(cx + ih, iy, colw - ih, ih), n + (f > 0 ? "(+" + f + ")" : ""), c, TextAnchor.MiddleLeft, fs, true, false);
                    }
                    else
                    {
                        var lc = new Color(0.78f, 0.68f, 1f, al);
                        int cnt = Math.Max(1, rTpl[r].Count);
                        float ew = colw / cnt, isz = Math.Min(ih, ew * 0.62f);
                        for (int e = 0; e < cnt; e++)
                        {
                            int tpl = e < rTpl[r].Count ? rTpl[r][e] : 0, uses = e < rUse[r].Count ? rUse[r][e] : 0;
                            float ex = cx + e * ew;
                            var ico = IconFor(tpl);
                            if (ico != null) Ui.Pic(new Rect(ex, iy + (ih - isz) / 2f, isz, isz), ico, new Rect(0f, 0f, 1f, 1f), new Color(1f, 1f, 1f, al));
                            else Ui.Pic(new Rect(ex, iy + (ih - isz) / 2f, isz, isz), LeaderTex(), new Rect(0f, 0f, 1f, 1f), lc);
                            Ui.Label(new Rect(ex + isz + 2 * s, iy, ew - isz - 2 * s, ih), "x" + uses, lc, TextAnchor.MiddleLeft, fs, true, false);
                        }
                    }
                    cx += colw;
                }

                // bottom: passed? cards left in his hand
                float by = y0 + bh * 0.77f, bhh = bh * 0.2f;
                string res = Result(r);
                Color rc = res == "Win" ? new Color(0.45f, 1f, 0.45f, al) : res == "Loss" ? new Color(1f, 0.45f, 0.45f, al) : new Color(0.85f, 0.85f, 0.85f, al);
                Ui.Label(new Rect(x + 8 * s, by, bw * 0.4f, bhh), res, rc, TextAnchor.MiddleLeft, fs, true, false);
                Ui.Label(new Rect(x + bw * 0.4f, by, bw * 0.6f - 8 * s, bhh), (frozen[r] ? "Passed with " + handLast[r] : handLast[r] + " in hand"), new Color(0.8f, 0.85f, 1f, al), TextAnchor.MiddleRight, fsm, true, false);
                // the "+" button and the list of what he played from his own deck in this round
                {
                    var br = new Rect(x, y0, bw, bh);
                    var pb = new Rect(x + bw - 22 * s, y0 + 4 * s, 16 * s, 16 * s);
                    Ui.Box(pb, new Color(1f, 1f, 1f, pinned[r] ? 0.35f : 0.18f * al + 0.05f));
                    Ui.Label(pb, pinned[r] ? "-" : "+", new Color(1f, 1f, 1f, al), TextAnchor.MiddleCenter, fs, true, false);
                    var list = plays[r];
                    float rh = fs * 1.4f, ph = Math.Max(1, list.Count) * rh + 8 * s;
                    var pn = new Rect(x, y0 + bh, bw, ph);   // directly under the box, so the mouse can move down into it
                    if (pinned[r] || br.Contains(mp) || (hoverList == r && pn.Contains(mp)))
                    {
                        hoverList = r;
                        Ui.Box(pn, new Color(0.06f, 0.06f, 0.08f, 0.92f * al), true);
                        if (list.Count == 0) Ui.Label(new Rect(pn.x + 6 * s, pn.y + 4 * s, pn.width - 12 * s, rh), "nothing played yet", new Color(0.8f, 0.8f, 0.8f, al), TextAnchor.MiddleLeft, fsm, false, false);
                        int num = 0;
                        for (int q = 0; q < list.Count; q++)
                        {
                            Color lc2 = list[q].Gold ? gc : bc;
                            string nm; if (!Overlay.Names.TryGetValue(list[q].Id, out nm)) nm = "#" + list[q].Id;
                            float ly = pn.y + 4 * s + q * rh;
                            float ind = list[q].Summoned ? fs * 1.3f : 0f;   // pulled out of the deck by the card above: indented, not numbered
                            string head = list[q].Summoned ? "" : (++num) + ". ";
                            Ui.Label(new Rect(pn.x + 6 * s + ind, ly, pn.width - 40 * s - ind, rh), head + nm, lc2, TextAnchor.MiddleLeft, fsm, true, false);
                            Ui.Label(new Rect(pn.x + pn.width - 36 * s, ly, 30 * s, rh), list[q].Prov.ToString(), lc2, TextAnchor.MiddleRight, fsm, true, false);
                        }
                    }
                    else if (hoverList == r) hoverList = 0;
                }
            }
        }
    }

    // Where a card that creates a card in a deck puts it ("top" / "bottom"), by the name of the creating card. The text of such a card says it,
    // but the game's own index does not. deckplace.txt (one "Card name=top|bottom" per line) can be extended by hand.
    internal static class DeckPlace
    {
        private static Dictionary<string, string> map;
        private static string FilePath { get { return Path.Combine(Plugin.Dir, "deckplace.txt"); } }
        private static readonly Dictionary<int, string> byText = new Dictionary<int, string>();
        // the name comes as "#51:Contaminator"; first the hand-made list, then the card's own tooltip ("... at the bottom of your opponent's deck")
        public static string Get(string name, int templateId)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (map == null) Load();
            name = System.Text.RegularExpressions.Regex.Replace(name.Trim(), @"^#\d+:", "");
            string v;
            if (map.TryGetValue(name, out v)) return v;
            if (templateId == 0) return null;
            if (byText.TryGetValue(templateId, out v)) return v;
            v = FromTooltip(templateId, name);
            byText[templateId] = v;
            return v;
        }
        private static string FromTooltip(int templateId, string name)
        {
            try
            {
                var asm = Probe.GameAsm; if (asm == null) return null;
                var mgrT = asm.GetType("Localization.LocalizationManager"); if (mgrT == null) return null;
                var inst = mgrT.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetValue(null); if (inst == null) return null;
                string txt = mgrT.GetMethod("TryGetTranslationText", new[] { typeof(string) }).Invoke(inst, new object[] { templateId + "_tooltip" }) as string;
                if (string.IsNullOrEmpty(txt) || txt == templateId + "_tooltip") return null;
                string t = System.Text.RegularExpressions.Regex.Replace(txt, "<[^>]*>", "").ToLowerInvariant();
                bool bot = t.Contains("bottom of"), top = t.Contains("top of");
                string res = bot && !top ? "bottom" : top && !bot ? "top" : null;
                Probe.Write("DECKPLACE " + name + " (" + templateId + "): " + (res ?? "unknown") + " <- " + t);
                return res;
            }
            catch (Exception ex) { Probe.Write("DECKPLACE failed " + ex.GetType().Name + " " + ex.Message); return null; }
        }
        private static void Load()
        {
            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(FilePath))
                    File.WriteAllText(FilePath, "# card that puts a card into a deck = top or bottom of that deck (one per line)\r\nCynthia=top\r\nContaminator=bottom\r\nHenry var Attre=bottom\r\n");
                foreach (var raw in File.ReadAllLines(FilePath))
                {
                    string line = raw.Trim();
                    int eq = line.LastIndexOf('=');
                    if (line.Length == 0 || line[0] == '#' || eq <= 0) continue;
                    string v = line.Substring(eq + 1).Trim().ToLowerInvariant();
                    if (v == "top" || v == "bottom") map[line.Substring(0, eq).Trim()] = v;
                }
            }
            catch (Exception) { }
        }
    }

    // F10: lists the textures and sprites that are loaded right now (card art for the deck list has to be found among them)
    internal static class TextureScan
    {
        public static void Run()
        {
            var sb = new StringBuilder();
            foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>())
                if (t != null) sb.AppendLine("T " + t.name + " " + t.width + "x" + t.height);
            foreach (var sp in Resources.FindObjectsOfTypeAll<Sprite>())
                if (sp != null) sb.AppendLine("S " + sp.name + " " + (sp.texture != null ? sp.texture.name : ""));
            File.WriteAllText(Path.Combine(Plugin.Dir, "textures.txt"), sb.ToString());
            Probe.Write("textures.txt written");
        }
    }

    // Writes the members of the game types we still need to read (names only, no native pointers).
    internal static class TypeDump
    {
        private static readonly string[] Names =
        {
            "GwentGameplay.GameController", "GwentGameplay.Location", "GwentGameplay.LocationData", "GwentGameplay.ELocation",
            "GwentGameplay.Snapshot", "GwentGameplay.SnapshotManager", "GwentGameplay.VisibilityManager", "GwentGameplay.ECardVisibility",
            "GwentGameplay.EActionID", "GwentGameplay.EGameMode", "GwentGameplay.EReplayMode", "GwentGameplay.PlayerInfo",
            "GwentGameplay.Settings.BattleSettings", "GwentGameplay.AAction", "GwentGameplay.AHistoryEntry", "GwentGameplay.HashHistoryEntry",
            "GwentGameplay.EMoveReason", "GwentGameplay.CardPosition", "GwentVisuals.BattleHandler", "GwentUnity.AppMatchState",
            "GwentGameplay.AGameManager", "GwentGameplay.Spectator", "GwentGameplay.GameReplay",
            "GwentUnity.TexturesManager", "GwentUnity.CardRenderUnit", "GwentUnity.CardViewAssetComponent", "GwentUnity.GraphicsQuality", "GwentGameplay.CardDefinition", "GwentUnity.ComplexRequest"
        };

        public static void Run()
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => { try { return a.GetName().Name == "Assembly-CSharp"; } catch (Exception) { return false; } });
            if (assembly == null) return;
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }

            var wanted = new List<Type>();
            foreach (var n in Names) { var t = assembly.GetType(n, false); if (t != null) wanted.Add(t); }
            wanted.AddRange(types.Where(t => t.FullName != null && t.FullName.StartsWith("GwentGameplay.") && t.Name.Contains("HistoryEntry") && !wanted.Contains(t)));

            using (var w = new StreamWriter(Path.Combine(Plugin.Dir, "types_extra.txt"), false, Encoding.UTF8))
            {
                foreach (var t in wanted) Write(w, t);
            }
            Probe.Write("types_extra.txt written (" + wanted.Count + " types)");
        }

        private static void Write(TextWriter w, Type type)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            string baseName = "";
            try { baseName = type.BaseType != null ? type.BaseType.FullName : ""; } catch (Exception) { }
            w.WriteLine("TYPE " + type.FullName + (baseName.Length > 0 ? " : " + baseName : ""));
            try
            {
                foreach (var f in type.GetFields(flags))
                {
                    if (f.Name.StartsWith("NativeFieldInfoPtr") || f.Name.StartsWith("NativeMethodInfoPtr") || f.Name.StartsWith("NativeClassPtr") || f.Name.Contains("BackingField")) continue;
                    w.WriteLine("  F " + f.Name + " : " + Safe(() => f.FieldType));
                }
            }
            catch (Exception ex) { w.WriteLine("  (fields failed: " + ex.GetType().Name + ")"); }
            try
            {
                foreach (var p in type.GetProperties(flags))
                    w.WriteLine("  P " + p.Name + " : " + Safe(() => p.PropertyType));
            }
            catch (Exception ex) { w.WriteLine("  (properties failed: " + ex.GetType().Name + ")"); }
            try
            {
                foreach (var m in type.GetMethods(flags))
                {
                    if (m.IsSpecialName) continue;
                    string pars = "";
                    try { pars = string.Join(", ", m.GetParameters().Select(pi => Safe(() => pi.ParameterType) + " " + pi.Name)); } catch (Exception) { }
                    w.WriteLine("  M " + Safe(() => m.ReturnType) + " " + m.Name + "(" + pars + ")");
                }
            }
            catch (Exception ex) { w.WriteLine("  (methods failed: " + ex.GetType().Name + ")"); }
            w.WriteLine();
        }

        private static string Safe(Func<Type> getter)
        {
            try { var t = getter(); return t == null ? "null" : (t.FullName ?? t.Name); } catch (Exception) { return "?"; }
        }
    }
}
