using System;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TeamQuests.Client.Ui;

/// <summary>手搭 UGUI 的小工具（参考 QuickWheel）：字体取游戏内 TMP 字体，按钮/文字全代码生成</summary>
internal static class UiKit
{
    public static readonly Color White = new Color(0.92f, 0.92f, 0.90f, 1f);
    public static readonly Color Dim = new Color(0.62f, 0.63f, 0.60f, 1f);
    public static readonly Color Gold = new Color(0.83f, 0.72f, 0.45f, 1f);
    public static readonly Color ErrorColor = new Color(0.95f, 0.36f, 0.32f, 1f);
    public static readonly Color BtnBg = new Color(0.19f, 0.20f, 0.20f, 1f);
    public static readonly Color BtnBgAccept = new Color(0.16f, 0.28f, 0.17f, 1f);
    public static readonly Color BtnBgDanger = new Color(0.34f, 0.12f, 0.12f, 1f);

    private static TMP_FontAsset _font;
    private static bool _fontSearched;
    private static Sprite _rounded;

    public static TMP_FontAsset Font
    {
        get
        {
            if (!_fontSearched) FindFont();
            return _font;
        }
    }

    /// <summary>左上角锚点 + 左上角轴心：x 向右、y 向下（单位=像素）</summary>
    public static RectTransform CreateRect(Transform parent, string name, float x, float y, float w, float h)
    {
        var go = new GameObject(name, new Il2CppSystem.Type[] { Il2CppType.Of<RectTransform>() });
        go.transform.SetParent(parent, false);
        var rt = go.GetComponent(Il2CppType.Of<RectTransform>()).TryCast<RectTransform>();
        rt.anchorMin = new Vector2(0f, 1f);
        rt.anchorMax = new Vector2(0f, 1f);
        rt.pivot = new Vector2(0f, 1f);
        rt.anchoredPosition = new Vector2(x, -y);
        rt.sizeDelta = new Vector2(w, h);
        rt.localScale = Vector3.one;
        return rt;
    }

    public static TextMeshProUGUI CreateText(Transform parent, string name, float x, float y, float w, float h,
        string text, float fontSize, Color color, TextAlignmentOptions align = TextAlignmentOptions.Left)
    {
        var rt = CreateRect(parent, name, x, y, w, h);
        var tmp = rt.gameObject.AddComponent(Il2CppType.Of<TextMeshProUGUI>()).TryCast<TextMeshProUGUI>();
        tmp.raycastTarget = false;
        tmp.fontSize = fontSize;
        tmp.alignment = align;
        tmp.color = color;
        tmp.text = text ?? "";
        var f = Font;
        if (f != null) tmp.font = f;
        return tmp;
    }

    public static Button CreateButton(Transform parent, string name, float x, float y, float w, float h,
        string label, Action onClick, Color? bg = null, float fontSize = 15f)
    {
        var rt = CreateRect(parent, name, x, y, w, h);

        var img = rt.gameObject.AddComponent(Il2CppType.Of<Image>()).TryCast<Image>();
        img.sprite = RoundedSprite;
        img.color = bg ?? BtnBg;
        img.raycastTarget = true;

        var btn = rt.gameObject.AddComponent(Il2CppType.Of<Button>()).TryCast<Button>();
        btn.targetGraphic = img;
        var cb = btn.colors;
        cb.normalColor = Color.white;
        cb.highlightedColor = new Color(1.3f, 1.3f, 1.3f, 1f);
        cb.pressedColor = new Color(0.8f, 0.8f, 0.8f, 1f);
        cb.selectedColor = Color.white;
        cb.disabledColor = new Color(0.5f, 0.5f, 0.5f, 0.5f);
        cb.colorMultiplier = 1f;
        cb.fadeDuration = 0.05f;
        btn.colors = cb;

        var trt = CreateRect(rt, "Label", 0f, 0f, w, h);
        trt.anchorMin = Vector2.zero;
        trt.anchorMax = Vector2.one;
        trt.pivot = new Vector2(0.5f, 0.5f);
        trt.offsetMin = Vector2.zero;
        trt.offsetMax = Vector2.zero;
        var tmp = trt.gameObject.AddComponent(Il2CppType.Of<TextMeshProUGUI>()).TryCast<TextMeshProUGUI>();
        tmp.raycastTarget = false;
        tmp.fontSize = fontSize;
        tmp.alignment = TextAlignmentOptions.Center;
        tmp.color = White;
        tmp.text = label ?? "";
        var f = Font;
        if (f != null) tmp.font = f;

        if (onClick != null)
        {
            var act = DelegateSupport.ConvertDelegate<UnityEngine.Events.UnityAction>(new Action(() =>
            {
                try { onClick(); }
                catch (Exception ex) { Plugin.LogError($"[TeamQuests] 按钮事件异常: {ex}"); }
            }));
            btn.onClick.AddListener(act);
        }

        return btn;
    }

    public static void DestroyChildren(Transform t)
    {
        if (t == null) return;
        for (int i = t.childCount - 1; i >= 0; i--)
        {
            var c = t.GetChild(i);
            if (c == null) continue;
            c.SetParent(null, false);
            UnityEngine.Object.Destroy(c.gameObject);
        }
    }

    public static Sprite RoundedSprite
    {
        get
        {
            if (_rounded == null) _rounded = MakeRoundedSquareSprite(64, 0.22f);
            return _rounded;
        }
    }

    private static void FindFont()
    {
        _fontSearched = true;
        try
        {
            TMP_FontAsset fallback = null;
            var arr = Resources.FindObjectsOfTypeAll(Il2CppType.Of<TMP_FontAsset>());
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    var fa = arr[i].TryCast<TMP_FontAsset>();
                    if (fa == null) continue;
                    if (!string.IsNullOrEmpty(fa.name) && fa.name.IndexOf("Bender", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _font = fa;
                        return;
                    }
                    if (fallback == null && fa.material != null) fallback = fa;
                }
            }
            var def = TMP_Settings.defaultFontAsset;
            _font = def != null ? def : fallback;
        }
        catch
        {
            _font = null;
        }
    }

    private static Sprite MakeRoundedSquareSprite(int size, float cornerRatio)
    {
        var px = new Color32[size * size];
        float half = size * 0.5f;
        float r = size * cornerRatio;
        float inner = half - r;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float qx = Mathf.Abs(x + 0.5f - half) - inner;
                float qy = Mathf.Abs(y + 0.5f - half) - inner;
                float ox = Mathf.Max(qx, 0f);
                float oy = Mathf.Max(qy, 0f);
                float d = Mathf.Sqrt(ox * ox + oy * oy) + Mathf.Min(Mathf.Max(qx, qy), 0f) - r;
                float f = Mathf.Clamp01(-d / 1.2f + 0.5f);
                px[y * size + x] = new Color32(255, 255, 255, (byte)(f * 255f));
            }
        }
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        tex.SetPixels32(new Il2CppStructArray<Color32>(px));
        tex.Apply();
        try
        {
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
        }
        catch { }
        return Sprite.Create(tex, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f), 100f);
    }
}
