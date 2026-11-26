using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.UI;

namespace GwentProbe
{
    // Diagnostics (only with "debuglog 1" in overlay.cfg) for the "choose a card" window of effects like Imperial Marine.
    // The window shows copies of the deck cards (ids 1000+, random order) and a copy does not point to the real card. This logs:
    //  - PICKER      the buttons (copy id and name) whenever the set changes
    //  - PICKERSEL   which button gets / loses the selection highlight, with the mouse position and the button's rectangle per camera
    //  - PICKERPOS   the rectangle of the first button for the first seconds after the window opened (is it on the screen after the animation?)
    //  - PICKERDEEP  the objects that handle the selection (lists, dictionaries): where does the game keep copy -> real card?
    internal static class PickerDiag
    {
        private class Btn { public object View; public UnityEngine.Object Obj; public int Id; public string Who; }

        private const BindingFlags Decl = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private static Type viewType, containerType;
        private static float next, nextSel, lastWrite, openedAt, nextPos;
        private static string last = "", lastLit = "";
        private static int logs, openDumps, selDumps, selLogs, posLogs, budget;
        private static bool open, dumpedThisOpening;
        private static int lastCount;
        private static bool camDumped;
        private static readonly List<Btn> buttons = new List<Btn>();
        private static readonly Dictionary<int, bool> lit = new Dictionary<int, bool>();

        public static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= next) { next = now + 0.3f; Scan(now); }
            if (open && now >= nextSel) { nextSel = now + 0.1f; PollSelection(); }
        }

        private static void Scan(float now)
        {
            if (viewType == null)
            {
                viewType = Probe.FindType("GwentVisuals.CardPickerCardButtonView");
                if (viewType == null) { next = now + 30f; Probe.Write("PICKER type GwentVisuals.CardPickerCardButtonView not found"); return; }
            }
            var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.From(viewType));
            if (found == null || found.Length == 0)
            {
                if (open) { Probe.Write("PICKER closed; last highlighted: " + (lastLit.Length > 0 ? lastLit : "none")); }
                open = false; dumpedThisOpening = false; last = ""; buttons.Clear(); lit.Clear(); lastLit = ""; copyOf.Clear(); camDumped = false; HideMarks();
                return;
            }
            if (!open) { open = true; openedAt = now; nextPos = now; posLogs = 0; }

            buttons.Clear();
            foreach (var o in found)
            {
                try
                {
                    var view = Activator.CreateInstance(viewType, new object[] { o.Pointer });
                    var card = Probe.Get(view, "Card");
                    if (card == null) continue;
                    int id = Convert.ToInt32(Probe.Get(card, "Id"));
                    buttons.Add(new Btn { View = view, Obj = o, Id = id, Who = "#" + id + ":" + Probe.Get(Probe.Get(card, "Template"), "DebugName") });
                }
                catch (Exception ex) { Probe.Write("PICKER button failed " + ex.GetType().Name + ": " + ex.Message); }
            }
            ReadMapping();
            string ids = string.Join(" | ", buttons.Select(b => b.Who));
            if (ids != last && buttons.Count != lastCount) { dumpedThisOpening = false; openedAt = now; }   // a new window right after the previous one
            lastCount = buttons.Count;
            if (ids != last || now - lastWrite >= 8f)
            {
                if (logs++ < 40) Probe.Write("PICKER " + buttons.Count + " card button(s): " + ids);
                last = ids; lastWrite = now;
            }

            if (Probe.DebugLog && !dumpedThisOpening && buttons.Count > 0 && now - openedAt >= 1.0f && openDumps < 8)
            {
                dumpedThisOpening = true; openDumps++;
                try { Probe.Write("PICKERDEEP ==== open +" + (now - openedAt).ToString("0.0") + "s, " + buttons.Count + " buttons ===="); Targeted(Probe.Get(Probe.Handler(), "m_SelectChoicesHandlerComponent")); }
                catch (Exception ex) { Probe.Write("PICKERDEEP failed: " + ex); }
            }

            // the first seconds: is the button on the screen once the opening animation is over?
            if (Probe.DebugLog && buttons.Count > 0 && now >= nextPos && posLogs < 8)
            {
                nextPos = now + 1f; posLogs++;
                Probe.Write("PICKERPOS +" + (now - openedAt).ToString("0.0") + "s screen " + Screen.width + "x" + Screen.height + " " + buttons[0].Who + " " + Rects(buttons[0].Obj));
            }

        }

        // ---- marks on the window: the cards an Imperial Marine has already moved ----
        // The window shows copies (ids 1000+) of the deck cards. The request behind it lists the real card ids in the same order
        // as its copies (checked in the logs: copy #1000+i is the real card OriginalValidChoices[i]).
        private static readonly Dictionary<int, int> copyOf = new Dictionary<int, int>();

        private static void ReadMapping()
        {
            if (!buttons.Any(b => b.Id >= 1000)) return;
            try
            {
                var req = Probe.Get(Probe.Get(Probe.Handler(), "m_SelectChoicesHandlerComponent"), "m_Request");
                if (req == null) return;   // the game clears it when a card was clicked: keep what was read while the window was open
                var real = Probe.Get(req, "OriginalValidChoices");
                var copies = Probe.Get(req, "ValidChoices");
                if (real == null || copies == null) return;
                int count = Convert.ToInt32(Probe.Get(real, "Count"));
                if (count == 0 || count != Convert.ToInt32(Probe.Get(copies, "Count"))) return;
                var getReal = real.GetType().GetMethod("get_Item", new[] { typeof(int) });
                var getCopy = copies.GetType().GetMethod("get_Item", new[] { typeof(int) });
                for (int i = 0; i < count; i++)
                {
                    var c = getCopy.Invoke(copies, new object[] { i });
                    int copyId = Convert.ToInt32(Probe.Get(c, "Id"));
                    copyOf[copyId] = Convert.ToInt32(Boxed(getReal.Invoke(real, new object[] { i })).Split('/')[0]);
                }
            }
            catch (Exception ex) { Probe.Write("PICKER mapping failed " + ex.GetType().Name + ": " + ex.Message); }
        }

        private static int chosenReal;
        private static float chosenAt = -100f;

        // an Imperial Marine of mine was just tapped: the card highlighted in the window a moment ago is the one it moves
        public static void OnMarineTap()
        {
            if (chosenReal > 0 && Time.realtimeSinceStartup - chosenAt < 6f) { Probe.MarineChose(chosenReal); chosenReal = 0; }
            else Probe.Write("MARINE tap, but no card was chosen in the window (" + chosenReal + ", " + (Time.realtimeSinceStartup - chosenAt).ToString("0.0") + "s ago)");
        }

        // ---- the marker lives INSIDE the picker window ----
        // The window's UI canvas is seen by a camera that puts it off the screen; the cards are 3D meshes on layer 10, seen by the
        // orthographic 'Camera'. So the marker is made of plain meshes (primitive quads + a TextMesh) on the card's own layer,
        // as children of the card view: same camera, same place, and it moves/scales with the card. Nothing is injected.
        private class Mark { public GameObject Go; public TextMesh Txt; public string Label = ""; public int Lines; public float BaseSize, Em, Width; }
        private static readonly Dictionary<long, Mark> marks = new Dictionary<long, Mark>();
        private static Material goldMat, darkMat;
        private static Font markFont;

        private static Material MakeMat(Color c)
        {
            Shader sh = null; string used = "";
            foreach (var name in new[] { "Sprites/Default", "Unlit/Color", "UI/Default", "Hidden/Internal-Colored" })
            {
                sh = Shader.Find(name);
                if (sh != null) { used = name; break; }
            }
            if (sh == null) { Probe.Write("PICKERMARK no usable shader"); return null; }
            var m = new Material(sh);
            m.color = c;
            Probe.Write("PICKERMARK material shader " + used);
            return m;
        }

        // a flat box in the world, centred at 'center', size w x h, placed relative to the card view
        private static GameObject Piece(Transform parent, Vector3 lossy, Vector3 center, float w, float h, Material mat, string name)
        {
            var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
            q.name = name;
            var col = q.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);
            q.layer = parent.gameObject.layer;
            q.transform.SetParent(parent, false);
            q.transform.position = center;
            q.transform.rotation = Quaternion.identity;
            q.transform.localScale = new Vector3(w / Math.Max(1e-6f, lossy.x), h / Math.Max(1e-6f, lossy.y), 1f);
            var mr = q.GetComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return q;
        }

        private static Mark BuildMark(Btn b, int lines)
        {
            var cardView = Probe.Get(b.View, "View") as Component;
            if (cardView == null) throw new Exception("no card view");
            var renderers = cardView.GetComponentsInChildren<Renderer>(false);
            var bb = renderers[0].bounds;   // the card itself (first renderer of the card view)
            Vector3 c = bb.center; float w = bb.size.x, h = bb.size.y;
            var cardT = cardView.transform;
            var lossy = cardT.lossyScale;
            // toward the camera that shows the card: its backwards direction
            Vector3 toward = new Vector3(0f, 0f, -1f);
            foreach (var cam in Camera.allCameras)
                if (cam != null && cam.orthographic && (cam.cullingMask & (1 << cardView.gameObject.layer)) != 0) { toward = -cam.transform.forward; break; }
            Vector3 z = toward * 1.0f;
            if (goldMat == null) goldMat = MakeMat(new Color(1f, 0.82f, 0.25f, 1f));
            if (darkMat == null) darkMat = MakeMat(new Color(0f, 0f, 0f, 0.85f));
            if (goldMat == null || darkMat == null) throw new Exception("no material");

            var root = new GameObject("GwentProbeMark");
            root.layer = cardView.gameObject.layer;
            root.transform.SetParent(cardT, false);
            float t = w * 0.03f, lh = h * 0.045f, barH = lh * lines + t;   // one small line per source, under each other
            Piece(root.transform, lossy, c + new Vector3(0f, h / 2f - t / 2f, 0f) + z, w, t, goldMat, "top");
            Piece(root.transform, lossy, c + new Vector3(0f, -h / 2f + t / 2f, 0f) + z, w, t, goldMat, "bottom");
            Piece(root.transform, lossy, c + new Vector3(-w / 2f + t / 2f, 0f, 0f) + z, t, h, goldMat, "left");
            Piece(root.transform, lossy, c + new Vector3(w / 2f - t / 2f, 0f, 0f) + z, t, h, goldMat, "right");
            Vector3 barC = c + new Vector3(0f, h / 2f - barH / 2f - t, 0f) + z * 1.2f;
            Piece(root.transform, lossy, barC, w - 2f * t, barH, darkMat, "bar");

            var tgo = new GameObject("text");
            tgo.layer = root.layer;
            tgo.transform.SetParent(root.transform, false);
            tgo.transform.position = barC + z * 0.5f;
            tgo.transform.rotation = Quaternion.identity;
            tgo.transform.localScale = new Vector3(1f / Math.Max(1e-6f, lossy.x), 1f / Math.Max(1e-6f, lossy.y), 1f);
            var tm = tgo.AddComponent<TextMesh>();
            if (markFont == null) markFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            tm.font = markFont;
            tm.fontSize = 64; float em = lh / 1.25f, baseSize = em / (64f * 0.1f); tm.characterSize = baseSize;
            tm.richText = true; tm.anchor = TextAnchor.MiddleCenter; tm.alignment = TextAlignment.Center;
            tm.color = new Color(1f, 0.82f, 0.25f, 1f);
            var tr = tgo.GetComponent<MeshRenderer>();
            tr.sharedMaterial = markFont.material;
            tr.sortingOrder = 1000;
            Probe.Write("PICKERMARK built " + b.Who + " center " + c + " size " + w.ToString("0.00") + "x" + h.ToString("0.00") + " lossy " + lossy + " toward " + toward);
            return new Mark { Go = root, Txt = tm, BaseSize = baseSize, Em = em, Width = (w - 2f * t) * 0.95f, Lines = lines };
        }

        private static void HideMarks()
        {
            foreach (var m in marks.Values) { try { if (m.Go != null) m.Go.SetActive(false); } catch (Exception) { } }
            marks.Clear();
        }

        public static void Draw()
        {
            if (!open || buttons.Count == 0) return;
            foreach (var b in buttons)
            {
                int real = b.Id;
                if (b.Id >= 1000 && !copyOf.TryGetValue(b.Id, out real)) real = 0;
                var lines = real > 0 ? Mods.RichLines(real, Probe.NotMyStart(real)) : new List<Mods.Line>();   // a card of the opponent's graveyard becomes assimilated when chosen
                string label = string.Join("\n", lines.Select(l => l.Rich));
                try
                {
                    long key = ((Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)b.Obj).Pointer.ToInt64() ^ ((long)b.Id << 48);
                    Mark m;
                    marks.TryGetValue(key, out m);
                    if (m != null && m.Go == null) { marks.Remove(key); m = null; }
                    if (label.Length == 0) { if (m != null && m.Go.activeSelf) m.Go.SetActive(false); continue; }
                    if (m != null && m.Lines != lines.Count) { UnityEngine.Object.Destroy(m.Go); marks.Remove(key); m = null; }   // the bar height depends on the lines
                    if (m == null) { m = BuildMark(b, lines.Count); marks[key] = m; }
                    if (!m.Go.activeSelf) m.Go.SetActive(true);
                    if (m.Label != label)
                    {
                        m.Label = label; m.Txt.text = label;
                        int longest = lines.Max(l => l.Plain.Length);
                        m.Txt.characterSize = m.BaseSize * Math.Min(1f, m.Width / (longest * 0.6f * m.Em));   // a long line gets smaller to fit the card
                    }
                }
                catch (Exception ex) { if (markErrors++ < 5) Probe.Write("PICKERMARK failed " + ex.GetType().Name + ": " + ex.Message); }
            }
        }
        private static int markErrors;

        // the button that gets the selection highlight is the one the player is about to choose
        private static void PollSelection()
        {
            foreach (var b in buttons.ToList())
            {
                bool on = false;
                try { var go = Probe.Get(b.View, "m_SelectedHighlight") as GameObject; on = go != null && go.activeSelf; }
                catch (Exception) { }
                bool was;
                lit.TryGetValue(b.Id, out was);
                if (on == was) continue;
                lit[b.Id] = on;
                if (on)
                {
                    lastLit = b.Who;
                    int real;
                    if (b.Id < 1000) real = b.Id; else if (!copyOf.TryGetValue(b.Id, out real)) real = 0;
                    if (real > 0) { chosenReal = real; chosenAt = Time.realtimeSinceStartup; }
                }
                if (!Probe.DebugLog) continue;
                if (selLogs++ < 80)
                {
                    var mp = Input.mousePosition;
                    Probe.Write("PICKERSEL " + b.Who + (on ? " highlighted" : " no longer highlighted") + " | mouse (" + mp.x.ToString("0") + "," + (Screen.height - mp.y).ToString("0") + ") | " + Rects(b.Obj));
                }
                if (on && selDumps < 0)
                {
                    selDumps++;
                    try { DumpSelection("selection of " + b.Who); }
                    catch (Exception ex) { Probe.Write("PICKERDEEP failed: " + ex); }
                }
            }
        }

        // the screen rectangle of a button, for every camera that renders its layer (IMGUI-like pixels, origin top-left)
        private static string Rects(UnityEngine.Object obj)
        {
            try
            {
                var comp = obj.TryCast<Component>();
                var rt = comp.GetComponent<RectTransform>();
                var corners = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector3>(4);
                rt.GetWorldCorners(corners);
                Vector3 bl = corners[0], tr = corners[2];
                var sb = new System.Text.StringBuilder();
                foreach (var cam in Camera.allCameras)
                {
                    if (cam == null || (cam.cullingMask & (1 << comp.gameObject.layer)) == 0) continue;
                    var a = cam.WorldToScreenPoint(bl); var b = cam.WorldToScreenPoint(tr);
                    sb.Append("cam '").Append(cam.name).Append("' (").Append(a.x.ToString("0")).Append(',').Append((Screen.height - b.y).ToString("0")).Append(")-(")
                      .Append(b.x.ToString("0")).Append(',').Append((Screen.height - a.y).ToString("0")).Append(") ");
                }
                return sb.ToString();
            }
            catch (Exception ex) { return "rect failed " + ex.GetType().Name + ": " + ex.Message; }
        }

        private static void DumpSelection(string when)
        {
            Probe.Write("PICKERDEEP ==== " + when + " ====");
            var handler = Probe.Handler();
            Targeted(Probe.Get(handler, "m_SelectChoicesHandlerComponent"));
            Root("handler.SelectChoices", Probe.Get(handler, "m_SelectChoicesHandlerComponent"));
            if (containerType == null) containerType = Probe.FindType("GwentVisuals.CardPickerContainer");
            if (containerType != null)
            {
                var containers = UnityEngine.Object.FindObjectsOfType(Il2CppType.From(containerType));
                if (containers != null)
                    foreach (var c in containers)
                        Root("CardPickerContainer", Activator.CreateInstance(containerType, new object[] { c.Pointer }));
            }
            if (buttons.Count > 0)
            {
                Root("button.CardButtonControl", Probe.Get(buttons[0].View, "m_CardButtonControl"));
                Root("button.View", Probe.Get(buttons[0].View, "View"));
            }
        }

        // the lists that most likely hold the real cards behind the copies, written first and fully (ids and names)
        private static void Targeted(object choices)
        {
            if (choices == null) { Probe.Write("PICKERDEEP targeted: no choices handler"); return; }
            foreach (var name in new[] { "m_ValidChoiceCards", "m_ChoiceCardState", "m_SelectedChoiceCards" })
            {
                Probe.Write("PICKERDEEP >> choices." + name);
                Probe.Write("PICKERDEEP choices." + name + " " + ListText(Probe.Get(choices, name), 40));
            }
            Probe.Write("PICKERDEEP >> choices.m_Request");
            var req = Probe.Get(choices, "m_Request");
            if (req != null) Probe.Write("PICKERDEEP choices.m_Request " + Probe.DumpProps(req));
            if (req != null)
                foreach (var p in req.GetType().GetProperties(Decl))
                {
                    if (p.GetIndexParameters().Length != 0 || p.PropertyType.IsPrimitive || p.PropertyType == typeof(string) || p.PropertyType.IsEnum) continue;
                    Probe.Write("PICKERDEEP >> request." + p.Name);
                    object val; try { val = p.GetValue(req); } catch (Exception) { continue; }
                    if (val != null && Probe.Get(val, "Count") != null) Probe.Write("PICKERDEEP request." + p.Name + " " + ListText(val, 40));
                }
        }

        // a boxed Il2Cpp primitive: ToString() and, as a second opinion, Unbox<T>()
        private static string Boxed(object el)
        {
            string a = "?", b = "?";
            try { a = el.ToString(); } catch (Exception) { }
            try
            {
                string n = el.GetType().Name;
                Type prim = n == "UInt16" ? typeof(ushort) : n == "Int16" ? typeof(short) : n == "UInt32" ? typeof(uint) : n == "Boolean" ? typeof(bool) : typeof(int);
                var m = typeof(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase).GetMethod("Unbox").MakeGenericMethod(prim);
                b = Convert.ToString(m.Invoke(el, null));
            }
            catch (Exception) { }
            return a == b ? a : a + "/" + b;
        }

        private static string ListText(object list, int max)
        {
            if (list == null) return "null";
            try
            {
                int count = Convert.ToInt32(Probe.Get(list, "Count"));
                var get = list.GetType().GetMethod("get_Item", new[] { typeof(int) });
                var parts = new List<string>();
                for (int i = 0; i < count && i < max && get != null; i++)
                {
                    var el = get.Invoke(list, new object[] { i });
                    string t;
                    if (el == null) t = "null";
                    else if (Probe.Get(el, "Id") != null && Probe.Get(el, "Template") != null) t = "#" + Probe.Get(el, "Id") + ":" + Probe.Get(Probe.Get(el, "Template"), "DebugName");
                    else if (el.GetType().Name == "UInt16" || el.GetType().Name == "Int32" || el.GetType().Name == "Boolean" || el.GetType().Name == "Int16" || el.GetType().Name == "UInt32") t = Boxed(el);
                    else { t = Probe.DumpProps(el); if (t.Length > 300) t = t.Substring(0, 300); }
                    parts.Add(t);
                }
                return "[" + count + "] " + string.Join(" ; ", parts);
            }
            catch (Exception ex) { return "(list failed " + ex.GetType().Name + ": " + ex.Message + ")"; }
        }

        private static void Root(string label, object o)
        {
            budget = 120;
            Deep(label, o, 1, new HashSet<long>());
        }

        // an object, its objects one and two levels down, and the first items of its lists / dictionaries
        private static void Deep(string label, object o, int depth, HashSet<long> seen)
        {
            if (budget <= 0) return;
            if (o == null) { Probe.Write("PICKERDEEP " + label + " = null"); budget--; return; }
            var ob = o as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase;
            if (ob != null && !seen.Add((long)ob.Pointer)) return;
            budget--;
            Probe.Write("PICKERDEEP >> " + label + " props");
            Probe.Write("PICKERDEEP " + label + " " + Probe.DumpProps(o));
            if (depth <= 0) return;
            for (Type t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var p in t.GetProperties(Decl))
                {
                    if (budget <= 0) return;
                    if (p.GetIndexParameters().Length != 0 || p.Name.StartsWith("Native") || p.Name == "Pointer" || p.Name == "ObjectClass") continue;
                    var pt = p.PropertyType;
                    if (pt.IsPrimitive || pt == typeof(string) || pt.IsEnum) continue;
                    string tn = pt.Name;
                    if (tn.Contains("Event") || tn.Contains("Delegate") || tn.Contains("Action") || tn.Contains("Transform") || tn.Contains("GameObject") || tn.Contains("Logger") || tn.Contains("Binder") || tn.Contains("Camera")) continue;
                    object val;
                    Probe.Write("PICKERDEEP >> " + label + "." + p.Name);
                    try { val = p.GetValue(o); } catch (Exception) { continue; }
                    if (val == null) continue;
                    string sub = label + "." + p.Name;
                    var items = val as IEnumerable;
                    if (items != null) { budget--; Probe.Write("PICKERDEEP " + sub + " " + Items(items)); continue; }
                    // sub-objects: type name only (reading their properties is what can recurse in game code)
                    Probe.Write("PICKERDEEP " + sub + " : " + val.GetType().Name);
                }
            }
        }

        private static string Items(IEnumerable items, int max = 8)
        {
            var parts = new List<string>();
            int n = 0;
            try
            {
                foreach (var it in items)
                {
                    if (n++ < max) parts.Add(ItemText(it));
                    if (n >= 400) break;
                }
            }
            catch (Exception ex) { parts.Add("(enumerate failed " + ex.GetType().Name + ")"); }
            return "[" + n + "] " + string.Join(" ; ", parts);
        }

        private static string ItemText(object item)
        {
            if (item == null) return "null";
            try
            {
                var key = item.GetType().GetProperty("Key", Decl | BindingFlags.FlattenHierarchy);
                var val = item.GetType().GetProperty("Value", Decl | BindingFlags.FlattenHierarchy);
                if (key != null && val != null) return ItemText(key.GetValue(item)) + " => " + ItemText(val.GetValue(item));
                if (item is string || item.GetType().IsPrimitive || item.GetType().IsEnum) return item.ToString();
                if (Probe.Get(item, "Id") != null && Probe.Get(item, "Template") != null)
                    return "#" + Probe.Get(item, "Id") + ":" + Probe.Get(Probe.Get(item, "Template"), "DebugName");
                return item.GetType().Name;
            }
            catch (Exception) { return item.GetType().Name; }
        }
    }
}
