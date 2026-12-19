using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace CoopDivers.Plugin.UI;

/// <summary>
/// Native Dave the Diver pixel-art uGUI theme &amp; asset synthesizer.
/// Harvests the game's actual pixel TMP_FontAsset at runtime (preserving Cyrillic + Latin pixel typography)
/// and generates razor-sharp FilterMode.Point 9-sliced chamfered pixel frames matching the game's
/// ocean-teal dialogue panels, gold nameplates, keycap badges, and oxygen gauges.
/// </summary>
public static class NativeCoopTheme
{
    // Exact Dave the Diver palette sampled from in-game dialogue boxes, Depth HUD, and Gold nameplates
    public static readonly Color OceanDeep = new(0.035f, 0.115f, 0.185f, 0.99f);     // #091D2F
    public static readonly Color OceanInset = new(0.020f, 0.078f, 0.132f, 0.98f);    // #051422
    public static readonly Color OceanOuter = new(0.016f, 0.055f, 0.090f, 0.98f);    // #040E17
    public static readonly Color CyanBorder = new(0.169f, 0.718f, 0.851f, 1.00f);    // #2BB7D9
    public static readonly Color CyanHighlight = new(0.365f, 0.878f, 0.980f, 1.00f); // #5DE0FA
    public static readonly Color CyanSubtle = new(0.114f, 0.420f, 0.541f, 0.95f);    // #1D6B8A

    public static readonly Color GoldTop = new(0.961f, 0.788f, 0.239f, 1.00f);       // #F5C93D
    public static readonly Color GoldBottom = new(0.871f, 0.624f, 0.118f, 1.00f);    // #DE9F1E
    public static readonly Color GoldBorder = new(0.247f, 0.157f, 0.027f, 1.00f);    // #3F2807
    public static readonly Color GoldTextDark = new(0.110f, 0.070f, 0.015f, 1.00f);  // #1C1204

    public static readonly Color BtnNormalFill = new(0.071f, 0.212f, 0.314f, 0.96f); // #123650
    public static readonly Color BtnHoverFill = new(0.110f, 0.318f, 0.459f, 1.00f);  // #1C5175
    public static readonly Color BtnActiveFill = new(0.133f, 0.455f, 0.608f, 1.00f); // #22749B
    public static readonly Color BtnDangerFill = new(0.420f, 0.118f, 0.145f, 0.96f); // #6B1E25

    public static readonly Color TextPrimary = new(0.945f, 0.973f, 0.996f, 1.00f);   // #F1F8FE
    public static readonly Color TextMuted = new(0.620f, 0.780f, 0.870f, 1.00f);     // #9EC7DE
    public static readonly Color TextGold = new(1.000f, 0.855f, 0.320f, 1.00f);      // #FFDA52
    public static readonly Color TextCyan = new(0.365f, 0.890f, 0.990f, 1.00f);      // #5DE3FC
    public static readonly Color TextMint = new(0.440f, 0.965f, 0.690f, 1.00f);      // #70F6B0
    public static readonly Color TextDanger = new(1.000f, 0.370f, 0.370f, 1.00f);    // #FF5E5E

    private static TMP_FontAsset? _cachedGameFont;
    private static bool _spritesInitialized;

    public static Sprite OceanPanelSprite { get; private set; } = null!;
    public static Sprite OceanSubPanelSprite { get; private set; } = null!;
    public static Sprite GoldPlateSprite { get; private set; } = null!;
    public static Sprite ButtonNormalSprite { get; private set; } = null!;
    public static Sprite ButtonActiveSprite { get; private set; } = null!;
    public static Sprite ButtonDangerSprite { get; private set; } = null!;
    public static Sprite KeycapSprite { get; private set; } = null!;
    public static Sprite NameplatePillSprite { get; private set; } = null!;
    public static Sprite HudCardSprite { get; private set; } = null!;
    public static Sprite SolidWhiteSprite { get; private set; } = null!;

    public static bool IsRussian
    {
        get
        {
            try
            {
                if (Singleton<DR.Save.SaveSystem>.hasInstance && Singleton<DR.Save.SaveSystem>.Instance.UserOptionManager != null)
                {
                    var lang = Singleton<DR.Save.SaveSystem>.Instance.UserOptionManager.CurrentLanguage.ToString();
                    if (lang.IndexOf("Rus", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    if (!string.IsNullOrEmpty(lang) && lang.IndexOf("Eng", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                }
            }
            catch { }
            return Application.systemLanguage == SystemLanguage.Russian;
        }
    }

    public static string L(string ru, string en) => IsRussian ? ru : en;

    public static TMP_FontAsset? GetGameFont()
    {
        if (_cachedGameFont != null)
            return _cachedGameFont;

        try
        {
            // Prefer the exact font actively rendered on live game UI texts (guaranteed Cyrillic/CJK/Latin match!)
            var texts = UnityEngine.Object.FindObjectsByType<TMP_Text>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var t in texts)
            {
                if (t == null || t.font == null) continue;
                if (t.gameObject.name.StartsWith("Coop", StringComparison.Ordinal)) continue;
                if (t.font.name.IndexOf("Liberation", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                _cachedGameFont = t.font;
                return _cachedGameFont;
            }

            // Fallback: scan loaded TMP_FontAsset instances
            var fonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
            foreach (var f in fonts)
            {
                if (f == null) continue;
                if (f.name.IndexOf("Liberation", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                _cachedGameFont = f;
                return _cachedGameFont;
            }
            if (fonts.Length > 0)
                _cachedGameFont = fonts[0];
        }
        catch { }

        return _cachedGameFont ?? TMP_Settings.defaultFontAsset;
    }

    public static void EnsureSprites()
    {
        if (_spritesInitialized && OceanPanelSprite != null) return;
        _spritesInitialized = true;

        OceanPanelSprite = MakePixel9Slice(20, 20, OceanDeep, CyanBorder, CyanHighlight, OceanOuter, chamfer: 2, borderThickness: 2);
        OceanSubPanelSprite = MakePixel9Slice(16, 16, OceanInset, CyanSubtle, CyanSubtle, OceanOuter, chamfer: 1, borderThickness: 1);
        GoldPlateSprite = MakeTwoToneGold9Slice(20, 20, GoldTop, GoldBottom, GoldBorder);
        ButtonNormalSprite = MakePixel9Slice(16, 16, BtnNormalFill, CyanSubtle, CyanBorder, OceanOuter, chamfer: 1, borderThickness: 1);
        ButtonActiveSprite = MakePixel9Slice(16, 16, BtnActiveFill, GoldTop, GoldTop, OceanOuter, chamfer: 1, borderThickness: 2);
        ButtonDangerSprite = MakePixel9Slice(16, 16, BtnDangerFill, TextDanger, TextDanger, OceanOuter, chamfer: 1, borderThickness: 1);
        KeycapSprite = MakeKeycap9Slice();
        NameplatePillSprite = MakePixel9Slice(14, 14, new Color(0.018f, 0.070f, 0.122f, 0.94f), CyanBorder, CyanHighlight, OceanOuter, chamfer: 1, borderThickness: 1);
        HudCardSprite = MakePixel9Slice(18, 18, new Color(0.032f, 0.110f, 0.178f, 0.90f), CyanBorder, CyanHighlight, OceanOuter, chamfer: 2, borderThickness: 2);
        SolidWhiteSprite = MakeSolidSprite(Color.white);
    }

    private static Sprite MakeSolidSprite(Color c)
    {
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
        var px = new[] { c, c, c, c };
        tex.SetPixels(px);
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;
        var sp = Sprite.Create(tex, new Rect(0, 0, 2, 2), new Vector2(0.5f, 0.5f), 100f);
        sp.hideFlags = HideFlags.HideAndDontSave;
        return sp;
    }

    private static Sprite MakePixel9Slice(int w, int h, Color fill, Color border, Color topHighlight, Color outer, int chamfer, int borderThickness)
    {
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int dx = Math.Min(x, w - 1 - x);
                int dy = Math.Min(y, h - 1 - y);
                int cornerSum = dx + dy;

                if (cornerSum < chamfer)
                {
                    tex.SetPixel(x, y, Color.clear);
                }
                else if (dx == 0 || dy == 0 || cornerSum == chamfer)
                {
                    tex.SetPixel(x, y, outer);
                }
                else if (dx <= borderThickness || dy <= borderThickness || cornerSum <= chamfer + borderThickness)
                {
                    // Subtle lighter cyan specular highlight along the top bevel (signature Dave the Diver UI look!)
                    bool isTopEdge = y >= h - 1 - borderThickness && dx > chamfer;
                    tex.SetPixel(x, y, isTopEdge ? topHighlight : border);
                }
                else
                {
                    // Subtle vertical gradient inside ocean panels
                    float t = (float)y / (h - 1);
                    var c = Color.Lerp(fill * new Color(0.88f, 0.92f, 0.96f, 1f), fill * new Color(1.08f, 1.06f, 1.04f, 1f), t);
                    c.a = fill.a;
                    tex.SetPixel(x, y, c);
                }
            }
        }
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;

        int pad = chamfer + borderThickness + 2;
        var sp = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(pad, pad, pad, pad));
        sp.hideFlags = HideFlags.HideAndDontSave;
        return sp;
    }

    private static Sprite MakeTwoToneGold9Slice(int w, int h, Color top, Color bottom, Color border)
    {
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int dx = Math.Min(x, w - 1 - x);
                int dy = Math.Min(y, h - 1 - y);
                if (dx + dy < 2)
                {
                    tex.SetPixel(x, y, Color.clear);
                }
                else if (dx == 0 || dy == 0 || dx + dy == 2)
                {
                    tex.SetPixel(x, y, border);
                }
                else if (y == h - 2)
                {
                    tex.SetPixel(x, y, new Color(1f, 0.94f, 0.62f, 1f));
                }
                else
                {
                    tex.SetPixel(x, y, y >= h / 2 ? top : bottom);
                }
            }
        }
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;
        var sp = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(4, 4, 4, 4));
        sp.hideFlags = HideFlags.HideAndDontSave;
        return sp;
    }

    private static Sprite MakeKeycap9Slice()
    {
        const int w = 14, h = 14;
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        var bg = new Color(0.08f, 0.14f, 0.20f, 0.96f);
        var rim = new Color(0.84f, 0.92f, 0.97f, 0.95f);
        var bottomShadow = new Color(0.38f, 0.49f, 0.57f, 1f);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int dx = Math.Min(x, w - 1 - x);
                int dy = Math.Min(y, h - 1 - y);
                if (dx + dy < 1) tex.SetPixel(x, y, Color.clear);
                else if (y == 0) tex.SetPixel(x, y, OceanOuter);
                else if (y == 1) tex.SetPixel(x, y, bottomShadow);
                else if (dx == 0 || dy == 0) tex.SetPixel(x, y, rim);
                else tex.SetPixel(x, y, bg);
            }
        }
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;
        var sp = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(3, 3, 3, 3));
        sp.hideFlags = HideFlags.HideAndDontSave;
        return sp;
    }

    public static Image CreateSlicedImage(Transform parent, string name, Sprite sprite, Color? tint = null)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
        go.transform.SetParent(parent, false);
        var img = go.GetComponent<Image>();
        img.sprite = sprite;
        img.type = Image.Type.Sliced;
        img.color = tint ?? Color.white;
        img.pixelsPerUnitMultiplier = 1f;
        return img;
    }

    public static TextMeshProUGUI CreateText(Transform parent, string name, string text, float fontSize, Color color,
        TextAlignmentOptions align = TextAlignmentOptions.MidlineLeft, FontStyles style = FontStyles.Normal)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));
        go.transform.SetParent(parent, false);
        var tmp = go.GetComponent<TextMeshProUGUI>();
        var font = GetGameFont();
        if (font != null) tmp.font = font;
        tmp.text = text;
        tmp.fontSize = fontSize;
        tmp.color = color;
        tmp.alignment = align;
        tmp.fontStyle = style;
        tmp.richText = true;
        tmp.textWrappingMode = TextWrappingModes.NoWrap;
        tmp.raycastTarget = false;
        return tmp;
    }

    public static Button CreatePixelButton(Transform parent, string name, string label, float fontSize,
        Action onClick, Sprite? sprite = null, Color? textColor = null)
    {
        EnsureSprites();
        var img = CreateSlicedImage(parent, name, sprite ?? ButtonNormalSprite);
        var btn = img.gameObject.AddComponent<Button>();
        btn.targetGraphic = img;
        var colors = btn.colors;
        colors.normalColor = Color.white;
        colors.highlightedColor = new Color(1.18f, 1.24f, 1.30f, 1f);
        colors.pressedColor = new Color(0.84f, 0.90f, 0.96f, 1f);
        colors.disabledColor = new Color(0.55f, 0.58f, 0.62f, 0.7f);
        colors.fadeDuration = 0.06f;
        btn.colors = colors;
        btn.onClick.AddListener(() =>
        {
            try { onClick(); }
            catch { }
        });

        var txt = CreateText(img.transform, "Label", label, fontSize, textColor ?? TextPrimary, TextAlignmentOptions.Center, FontStyles.Bold);
        StretchFill(txt.rectTransform, 6, 6, 2, 2);
        return btn;
    }

    public static TMP_InputField CreatePixelInput(Transform parent, string name, string initialValue, float fontSize, string placeholder)
    {
        EnsureSprites();
        var bg = CreateSlicedImage(parent, name, OceanSubPanelSprite);
        var input = bg.gameObject.AddComponent<TMP_InputField>();
        input.targetGraphic = bg;

        var textArea = new GameObject("TextArea", typeof(RectTransform), typeof(RectMask2D));
        textArea.transform.SetParent(bg.transform, false);
        StretchFill(textArea.GetComponent<RectTransform>(), 10, 10, 4, 4);

        var ph = CreateText(textArea.transform, "Placeholder", placeholder, fontSize, new Color(0.45f, 0.60f, 0.70f, 0.75f), TextAlignmentOptions.MidlineLeft);
        StretchFill(ph.rectTransform);
        var txt = CreateText(textArea.transform, "Text", initialValue, fontSize, TextPrimary, TextAlignmentOptions.MidlineLeft);
        StretchFill(txt.rectTransform);

        input.textViewport = textArea.GetComponent<RectTransform>();
        input.textComponent = txt;
        input.placeholder = ph;
        input.text = initialValue;
        input.caretColor = GoldTop;
        input.selectionColor = new Color(0.17f, 0.72f, 0.85f, 0.45f);
        return input;
    }

    public static void StretchFill(RectTransform rt, float left = 0, float right = 0, float bottom = 0, float top = 0)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(left, bottom);
        rt.offsetMax = new Vector2(-right, -top);
    }

    public static void RefreshFontOnTree(Transform root)
    {
        var font = GetGameFont();
        if (font == null || root == null) return;
        foreach (var tmp in root.GetComponentsInChildren<TMP_Text>(true))
        {
            if (tmp != null && tmp.font != font)
                tmp.font = font;
        }
    }
}
