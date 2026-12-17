using UnityEngine;

namespace Ro3Emu.ClientHooks
{
    /// <summary>
    /// Buy tabs for what the market sells but no tab lists (totem skill books put up for sale, no filter
    /// shows them). TradeTabTypeConfig holds five Buy tabs (equipment, blueprints, cards); TradeConfig rows with
    /// _iTrade 1 of _iType 2 (skill books 211/222), 7 (Divine Totems) and 9/911 (Material) match none, so a buyer never
    /// sees them. UI_Sys_TradeCellWidgetCtrl._getBuyTabData lists every _kClass 2 row; CheckItemInTab matches TradeConfig
    /// _iType to _kFTab and ItemConfig _iSubType to _kTabBtn; _iEquipIdentify is the ETradeItemSpecialType the query sends
    /// (0 for type 2 and 9, 1/2 for unappraised/appraised totems, as TradeService.SpecialTypeOf stores them).
    /// The names are the client's own unused UIWords (21223-21226, 63014), translated in every language.
    /// Rows carry every field: the config's own rows fall back to row 1 for missing ones, these must not need to.
    /// The client does not say where these tabs go: the ids 6-9, their order, the totem split by appraisal and the
    /// skill book tab's 211/222 are (inferred) from the unused, contiguous UIWords and the TradeConfig rows above.
    /// Injected before the pass challenge rows (PassChallenges), on its own, so a config reload puts them back.
    /// </summary>
    internal static class TradeTabs
    {
        internal static void Inject(Obf_R.Obf_ff dbm)
        {
            var tabs = PassChallenges.Values(dbm, "m_kCFG_TradeTabTypeConfig");
            if (tabs == null)
            {
                Debug.LogWarning("[Ro3Emu.TradeTabs] TradeTabTypeConfig missing; the market keeps its five Buy tabs");
                return;
            }
            Tab(tabs, 6, 2, 0, 63014, 211L, 222L); // Skill Book: Basic / Advanced Totem Skill Book
            Tab(tabs, 7, 7, 1, 21223);             // Totem (Unidentified)
            Tab(tabs, 8, 7, 2, 21224);             // Totem (Identified)
            Tab(tabs, 9, 9, 0, 21226, 911L);       // Material
            Debug.Log("[Ro3Emu.TradeTabs] 4 Buy tab(s) added");
        }

        private static void Tab(Obf_R.Obf_ff tabs, long id, long mainType, long special, long name, params object[] subTypes) =>
            PassChallenges.RawSet(tabs, id, PassChallenges.Row(
                "_iID", id, "_kClass", 2L, "_kFTab", mainType, "_iEquipIdentify", special, "_kFTabName", name,
                "_kRule", PassChallenges.List(), "_kTabBtn", PassChallenges.List(subTypes)));
    }
}
