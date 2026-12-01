using System;
using UnityEngine;

namespace Ro3Emu.ClientHooks
{
    /// <summary>
    /// The EXP labels of the Auto-Battle Rewards window (UI_Sys_OnHook_IncomeWidget, issue #788). The widget shows the
    /// Base EXP item (100, m_kWT_Pan_ItemBase) with its count (m_kTTXT_BossExPNum, itemDropCount[100]) on the left and the
    /// Job EXP item (101) with its count on the right, but the two captions are static texts of its prefab, set from
    /// LanguageKV by id: the left one is 37133 ("Job EXP", "JOB经验" ...), the right one 37132 ("BASE EXP"), in every
    /// language the client ships. So the original reads "Job EXP" under the BASE icon and its base count. The two texts
    /// are swapped in LanguageKV, whatever the language, so each caption names its icon and count. Inferred: nothing
    /// else shows these two ids (they sit with the window's own texts, 37129 "EXP Gained").
    /// </summary>
    public static class AfkExpLabels
    {
        private const long LeftCaption = 37133, RightCaption = 37132;

        /// <summary>From LuaPatches.Tick, once per LuaEnv.</summary>
        internal static void Install(Obf_R.Obf_ff global)
        {
            try
            {
                var texts = global?.Obf_RuA<Obf_R.Obf_ff>("LanguageKV");
                string left = Des(texts, LeftCaption), right = Des(texts, RightCaption);
                if (left == null || right == null || left == right)
                {
                    Debug.LogWarning("[Ro3Emu.AfkExpLabels] texts " + LeftCaption + "/" + RightCaption + " not found: captions left as they are");
                    return;
                }
                PassChallenges.Text(texts, LeftCaption, right);
                PassChallenges.Text(texts, RightCaption, left);
                Debug.Log("[Ro3Emu.AfkExpLabels] Auto-Battle Rewards captions now read \"" + right + "\" | \"" + left + "\"");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Ro3Emu.AfkExpLabels] " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>A LanguageKV row's text (indexed, so the client's lazy loader decodes it first), or null.</summary>
        private static string Des(Obf_R.Obf_ff texts, long id) => texts?.Obf_ruA<long, Obf_R.Obf_ff>(id)?.Obf_RuA<string>("_kDes");
    }
}
