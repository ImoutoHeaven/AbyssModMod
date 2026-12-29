using System;
using AbyssMod.Patches;
using TMPro;

namespace AbyssMod.Services;

/// <summary>
/// Updates TMP display text directly via IL2CPP-exposed <see cref="TMP_Text"/> properties,
/// mirroring native <c>TMP_Text.set_text(string)</c> without triggering the Harmony prefix
/// or forcing a synchronous mesh rebuild, then notifies any enclosing <c>BaseEasyLayoutGroup</c>.
/// </summary>
public static class TmpTextHelper
{
    public static bool TrySetTextDirect(TMP_Text tmp, string text)
    {
        if (tmp == null || text == null)
            return false;

        try
        {
            if (!tmp.m_IsTextBackingStringDirty && string.Equals(tmp.m_text, text, StringComparison.Ordinal))
                return true;

            tmp.m_IsTextBackingStringDirty = false;
            tmp.m_text = text;
            tmp.m_inputSource = TMP_Text.TextInputSources.TextString;
            tmp.m_havePropertiesChanged = true;
            tmp.SetVerticesDirty();
            tmp.SetLayoutDirty();
            EasyLayoutTextPatch.NotifyTextChanged(tmp);
            return true;
        }
        catch (Exception e)
        {
            Logger.Warn($"TrySetTextDirect failed: {e.Message}");
            return false;
        }
    }
}
