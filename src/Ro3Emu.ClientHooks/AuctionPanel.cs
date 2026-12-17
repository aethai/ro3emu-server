using System;
using UnityEngine;

namespace Ro3Emu.ClientHooks
{
    /// <summary>
    /// The party auction panel that cannot be closed (#833): UI_Sys_Dungeon_AuctionPanelCtrl.OnOpen runs self:_init() before it
    /// gives m_kBTN_Close and m_kBTN_CloseTips their CloseSelf callbacks, so a Lua error anywhere in _init (its tabs, the
    /// currency widget, the selected lot's prices) leaves a panel whose close buttons do nothing. _init is replaced through
    /// the class table, as in EmoteWidget: it runs the original and, on an error, logs it and lets OnOpen go on to wire the
    /// buttons. The error itself still shows in Player.log, so its cause can be found.
    /// </summary>
    internal static class AuctionPanel
    {
        private static Obf_R.Obf_Ef _original;
        // Kept alive here: Lua holds the pushed delegate only weakly through xLua's object pool.
        private static readonly LuaPatches.SelfMethod Wrapper = Init;

        internal static void Install(Obf_R.Obf_ff panel)
        {
            _original = panel?.Obf_RuA<Obf_R.Obf_Ef>("_init");
            if (_original != null) panel.Obf_luA<string, LuaPatches.SelfMethod>("_init", Wrapper);
            Debug.Log("[Ro3Emu.LuaPatches] auction panel " + (_original != null ? "wrapped" : "method not found"));
        }

        private static void Init(Obf_R.Obf_ff self)
        {
            try { _original?.Obf_HuA(self); }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.LuaPatches] auction panel _init failed, close buttons kept: " + e.Message); }
        }
    }
}
