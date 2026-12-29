using System;
using AbyssMod.Patches;
using TMPro;

namespace AbyssMod.Services;

/// <summary>
/// Updates TMP display text directly via IL2CPP-exposed <see cref="TMP_Text.m_text"/>
/// and <see cref="TMP_Text.m_havePropertiesChanged"/> properties (avoiding HarmonyX
/// AccessTools.Field warnings and set_text prefix re-entry), then marks vertices/layout
/// dirty and notifies any enclosing <c>BaseEasyLayoutGroup</c>.
/// </summary>
public static class TmpTextHelper
{
    public static bool TrySetTextDirect(TMP_Text tmp, string text)
    {
        if (tmp == null || text == null)
            return false;

        try
        {
            tmp.m_text = text;
            tmp.m_havePropertiesChanged = true;
            tmp.SetVerticesDirty();
            tmp.SetLayoutDirty();
            tmp.ForceMeshUpdate(false, false);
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
