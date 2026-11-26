using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace GwentProbe
{
    // Immediate-mode drawing on top of built-in uGUI components (Canvas / Image / RawImage / Text).
    // Nothing is injected into IL2CPP: no custom MonoBehaviour, no OnGUI. Coordinates are IMGUI-like: pixels, origin top-left, y down.
    // Call Begin() once per frame, draw with Box / Dim / Edges / Pic / Label / Button / Toggle / Slider, then End().
    // Draw order = layers: Box (backgrounds) < Pic (pictures) < Dim < Edges (frames) < Label (text).
    internal static class Ui
    {
        public static float Mx, My;           // mouse position in IMGUI coordinates
        public static bool Down, Held, Up;    // left mouse button this frame

        private static GameObject root;
        private static CanvasGroup group;
        private static Font font;
        private static bool failed;
        private static int frameLogs;

        private static readonly Vector2 TL = new Vector2(0f, 1f);

        private class RectItem { public GameObject Go; public Image Img; public RectTransform Rt; }
        private class PicItem { public GameObject Go; public RawImage Img; public RectTransform Rt; }
        private class TextItem { public GameObject Go; public Text Txt; public Shadow Sh; public RectTransform Rt; }

        private class Layer
        {
            public GameObject Go;
            public List<RectItem> Rects = new List<RectItem>();
            public List<PicItem> Pics = new List<PicItem>();
            public List<TextItem> Texts = new List<TextItem>();
            public int UsedRects, UsedPics, UsedTexts, ActiveRects, ActivePics, ActiveTexts;
        }

        private static Layer lBg, lPic, lDim, lFrame, lText;

        private static Layer NewLayer(string name)
        {
            var layer = new Layer();
            layer.Go = new GameObject(name);
            layer.Go.transform.SetParent(root.transform, false);
            var rt = layer.Go.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = Vector2.zero; rt.offsetMax = Vector2.zero;
            return layer;
        }

        private static bool Build()
        {
            if (root != null) return true;
            if (failed) return false;
            try
            {
                root = new GameObject("GwentProbeUi");
                UnityEngine.Object.DontDestroyOnLoad(root);
                var canvas = root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 32000;
                root.AddComponent<GraphicRaycaster>();   // so that the windows can swallow the clicks meant for the board
                group = root.AddComponent<CanvasGroup>();
                font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                lBg = NewLayer("bg"); lPic = NewLayer("pic"); lDim = NewLayer("dim"); lFrame = NewLayer("frame"); lText = NewLayer("text");
                Probe.Write("UI built (font " + (font != null) + ")");
                return true;
            }
            catch (Exception ex)
            {
                failed = true;
                Probe.Write("UI build failed: " + ex);
                return false;
            }
        }

        public static void Begin()
        {
            if (!Build()) return;
            var mp = Input.mousePosition;
            Mx = mp.x; My = Screen.height - mp.y;
            Down = Input.GetMouseButtonDown(0); Held = Input.GetMouseButton(0); Up = Input.GetMouseButtonUp(0);
            group.alpha = Overlay.Alpha;
            foreach (var l in new[] { lBg, lPic, lDim, lFrame, lText }) { l.UsedRects = 0; l.UsedPics = 0; l.UsedTexts = 0; }
        }

        // hides the items that were not used this frame
        public static void End()
        {
            if (root == null) return;
            foreach (var l in new[] { lBg, lPic, lDim, lFrame, lText })
            {
                for (int i = l.UsedRects; i < l.ActiveRects; i++) l.Rects[i].Go.SetActive(false);
                for (int i = l.UsedPics; i < l.ActivePics; i++) l.Pics[i].Go.SetActive(false);
                for (int i = l.UsedTexts; i < l.ActiveTexts; i++) l.Texts[i].Go.SetActive(false);
                l.ActiveRects = l.UsedRects; l.ActivePics = l.UsedPics; l.ActiveTexts = l.UsedTexts;
            }
        }

        private static RectItem NextRect(Layer l)
        {
            RectItem it;
            if (l.UsedRects < l.Rects.Count) it = l.Rects[l.UsedRects];
            else
            {
                it = new RectItem();
                it.Go = new GameObject("r");
                it.Go.transform.SetParent(l.Go.transform, false);
                it.Img = it.Go.AddComponent<Image>();
                it.Rt = it.Go.GetComponent<RectTransform>();
                it.Rt.anchorMin = TL; it.Rt.anchorMax = TL; it.Rt.pivot = TL;
                l.Rects.Add(it);
            }
            l.UsedRects++;
            if (l.UsedRects > l.ActiveRects || !it.Go.activeSelf) it.Go.SetActive(true);
            return it;
        }

        private static PicItem NextPic(Layer l)
        {
            PicItem it;
            if (l.UsedPics < l.Pics.Count) it = l.Pics[l.UsedPics];
            else
            {
                it = new PicItem();
                it.Go = new GameObject("p");
                it.Go.transform.SetParent(l.Go.transform, false);
                it.Img = it.Go.AddComponent<RawImage>();
                it.Img.raycastTarget = false;
                it.Rt = it.Go.GetComponent<RectTransform>();
                it.Rt.anchorMin = TL; it.Rt.anchorMax = TL; it.Rt.pivot = TL;
                l.Pics.Add(it);
            }
            l.UsedPics++;
            if (l.UsedPics > l.ActivePics || !it.Go.activeSelf) it.Go.SetActive(true);
            return it;
        }

        private static TextItem NextText(Layer l)
        {
            TextItem it;
            if (l.UsedTexts < l.Texts.Count) it = l.Texts[l.UsedTexts];
            else
            {
                it = new TextItem();
                it.Go = new GameObject("t");
                it.Go.transform.SetParent(l.Go.transform, false);
                it.Txt = it.Go.AddComponent<Text>();
                it.Txt.font = font;
                it.Txt.raycastTarget = false;
                it.Txt.supportRichText = false;
                it.Txt.horizontalOverflow = HorizontalWrapMode.Overflow;
                it.Txt.verticalOverflow = VerticalWrapMode.Overflow;
                it.Sh = it.Go.AddComponent<Shadow>();
                it.Sh.effectColor = new Color(0f, 0f, 0f, 0.9f);
                it.Sh.effectDistance = new Vector2(1f, -1f);
                it.Rt = it.Go.GetComponent<RectTransform>();
                it.Rt.anchorMin = TL; it.Rt.anchorMax = TL; it.Rt.pivot = TL;
                l.Texts.Add(it);
            }
            l.UsedTexts++;
            if (l.UsedTexts > l.ActiveTexts || !it.Go.activeSelf) it.Go.SetActive(true);
            return it;
        }

        private static void Place(RectTransform rt, Rect r)
        {
            rt.anchoredPosition = new Vector2(r.x, -r.y);
            rt.sizeDelta = new Vector2(r.width, r.height);
        }

        // a filled rectangle; block = true: it also swallows the clicks of the UI under it (windows)
        public static void Box(Rect r, Color c, bool block = false)
        {
            if (root == null) return;
            var it = NextRect(lBg);
            it.Img.color = c; it.Img.raycastTarget = block;
            Place(it.Rt, r);
        }

        public static void Dim(Rect r, Color c)
        {
            if (root == null) return;
            var it = NextRect(lDim);
            it.Img.color = c; it.Img.raycastTarget = false;
            Place(it.Rt, r);
        }

        // a frame of thickness t (inside the rectangle)
        public static void Edges(Rect r, float t, Color c)
        {
            if (root == null) return;
            EdgeRect(new Rect(r.x, r.y, r.width, t), c);
            EdgeRect(new Rect(r.x, r.yMax - t, r.width, t), c);
            EdgeRect(new Rect(r.x, r.y, t, r.height), c);
            EdgeRect(new Rect(r.xMax - t, r.y, t, r.height), c);
        }

        private static void EdgeRect(Rect r, Color c)
        {
            var it = NextRect(lFrame);
            it.Img.color = c; it.Img.raycastTarget = false;
            Place(it.Rt, r);
        }

        // a picture; uv = the part of the texture that is shown (bottom-left origin, like Unity), tint multiplies the colors
        public static void Pic(Rect r, Texture tex, Rect uv, Color tint)
        {
            if (root == null || tex == null) return;
            var it = NextPic(lPic);
            it.Img.texture = tex; it.Img.uvRect = uv; it.Img.color = tint;
            Place(it.Rt, r);
        }

        public static void Label(Rect r, string text, Color c, TextAnchor align, int size, bool bold, bool shadow)
        {
            if (root == null) return;
            var it = NextText(lText);
            it.Txt.text = text;
            it.Txt.color = c;
            it.Txt.alignment = align;
            it.Txt.fontSize = Math.Max(1, size);
            it.Txt.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            it.Sh.enabled = shadow;
            Place(it.Rt, r);
        }

        private static bool Hit(Rect r) { return r.Contains(new Vector2(Mx, My)); }

        // true on the frame it was clicked
        public static bool Button(Rect r, string label, int size)
        {
            bool hover = Hit(r);
            Box(r, hover ? new Color(0.30f, 0.30f, 0.34f, 0.95f) : new Color(0.18f, 0.18f, 0.21f, 0.95f), true);
            Label(r, label, Color.white, TextAnchor.MiddleCenter, size, false, false);
            return Down && hover;
        }

        public static bool Toggle(Rect r, bool value, string label, int size)
        {
            float s = Math.Min(r.height - 4f, size * 1.1f);
            var boxR = new Rect(r.x, r.y + (r.height - s) / 2f, s, s);
            Box(boxR, new Color(0.18f, 0.18f, 0.21f, 0.95f), true);
            if (value) Box(new Rect(boxR.x + s * 0.2f, boxR.y + s * 0.2f, s * 0.6f, s * 0.6f), new Color(1f, 0.85f, 0.4f, 1f));
            Label(new Rect(r.x + s + 6f, r.y, r.width - s - 6f, r.height), label, Color.white, TextAnchor.MiddleLeft, size, false, false);
            if (Down && Hit(r)) value = !value;
            return value;
        }

        private static int activeSlider = -1;

        public static float Slider(int id, Rect r, float value, float min, float max)
        {
            float ty = r.y + r.height / 2f - 2f;
            Box(new Rect(r.x, ty, r.width, 4f), new Color(0.35f, 0.35f, 0.4f, 0.95f), true);
            if (Down && Hit(r)) activeSlider = id;
            if (!Held) activeSlider = -1;
            if (activeSlider == id) value = min + Math.Max(0f, Math.Min(1f, (Mx - r.x) / r.width)) * (max - min);
            float f = (value - min) / (max - min);
            Box(new Rect(r.x + f * r.width - 5f, r.y + r.height / 2f - 9f, 10f, 18f), new Color(1f, 0.85f, 0.4f, 1f));
            return value;
        }
    }
}
