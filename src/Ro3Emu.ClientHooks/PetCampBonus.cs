using System;
using System.Collections.Generic;
using UnityEngine;

namespace Ro3Emu.ClientHooks
{
    /// <summary>
    /// The server's own pet faction bonus (Ro3Emu:PetCampAttributes, #685) in the client's pet panels. The client reads
    /// PublicParamConfig.PetCampDestinyAttribute ([[attribute, value], ...]) as a plain field of the publicparamconfig
    /// module wherever it shows a faction bonus: LC_PetHelper.GetPetAttributeInfo, UI_Sys_Pet_LineUp_TipsWidgetCtrl
    /// ._processPetAttributes, UI_Sys_Pet_GrowthPreviewPanelCtrl (the faction combination lines,
    /// PetOverviewCampCombineDesc) and UI_Sys_Pet_SkillTipsPanelModel. Each of them shows the bonus of the active
    /// faction, the one Lua_CFG_PetBaseConfig.GetActivateCampByData(data) returns for the lineup. When the server sends
    /// "petcamp 2=1031:1500,1041:1500;3=1061:1500" over message 77012 at login, the wrapped GetActivateCampByData puts
    /// the list of the faction it returns into that field (the client's own row for a faction the server left out), so
    /// those readers show what the server applies. GetActivateCampByData also runs for other lineups (the climb tower,
    /// the genre manual), and then the field follows that lineup's faction until the player's own is computed again
    /// (inferred: the panels recompute it before they draw). A logout restores the client's row.
    /// </summary>
    public static class PetCampBonus
    {
        /// <summary>A config method called as cfg:Method(data) -> camp.</summary>
        public delegate object DataLookup(object self, object data);

        // Kept alive here: Lua holds the pushed delegates only weakly through xLua's object pool.
        private static readonly DataLookup ActivateCampWrapper = ActivateCamp;

        private const string Field = "PetCampDestinyAttribute";
        private static readonly Dictionary<long, List<KeyValuePair<long, long>>> Overrides = new Dictionary<long, List<KeyValuePair<long, long>>>();
        private static readonly Dictionary<long, Obf_R.Obf_ff> Tables = new Dictionary<long, Obf_R.Obf_ff>();
        private static Obf_R.Obf_Ef _getActivateCamp;
        private static Obf_R.Obf_ff _param;
        private static Obf_R.Obf_ff _global;
        private static object _original;

        /// <summary>From LuaPatches.Tick, once per LuaEnv: the config class (require "lua_cfg_petbaseconfig") and the
        /// publicparamconfig module.</summary>
        internal static void Install(Obf_R.Obf_ff global, Obf_R.Obf_ff petBaseConfig, Obf_R.Obf_ff publicParam)
        {
            _getActivateCamp = null;
            Tables.Clear();
            try
            {
                var getActivateCamp = petBaseConfig?.Obf_RuA<Obf_R.Obf_Ef>("GetActivateCampByData");
                if (getActivateCamp == null || publicParam == null)
                {
                    Debug.LogWarning("[Ro3Emu.PetCampBonus] GetActivateCampByData or publicparamconfig not found; faction bonus stays the client's");
                    return;
                }
                _global = global;
                _param = publicParam;
                _original = publicParam.Obf_RuA<object>(Field);
                _getActivateCamp = getActivateCamp;
                petBaseConfig.Obf_luA<string, DataLookup>("GetActivateCampByData", ActivateCampWrapper);
                Debug.Log("[Ro3Emu.PetCampBonus] installed (" + Overrides.Count + " faction override(s))");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Ro3Emu.PetCampBonus] not wrapped (" + e.GetType().Name + ": " + e.Message + ")");
            }
        }

        /// <summary>From Diagnostics (message 77012): "2=1031:1500,1041:1500;3=1061:1500" sets factions 2 and 3; "" clears.</summary>
        internal static void Command(string value)
        {
            Overrides.Clear();
            Tables.Clear();
            foreach (var camp in (value ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = camp.Split('=');
                if (kv.Length != 2 || !long.TryParse(kv[0].Trim(), out long id)) continue;
                var entries = new List<KeyValuePair<long, long>>();
                foreach (var entry in kv[1].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var pair = entry.Split(':');
                    if (pair.Length == 2 && long.TryParse(pair[0].Trim(), out long attribute) && long.TryParse(pair[1].Trim(), out long amount))
                        entries.Add(new KeyValuePair<long, long>(attribute, amount));
                }
                Overrides[id] = entries;
            }
            Restore();
            Debug.Log("[Ro3Emu.PetCampBonus] " + Overrides.Count + " faction override(s) from the server");
        }

        /// <summary>On logout: another server starts with the client's own faction bonus.</summary>
        internal static void ResetSession()
        {
            Overrides.Clear();
            Tables.Clear();
            Restore();
        }

        private static void Restore()
        {
            try { _param?.Obf_luA<string, object>(Field, _original); }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.PetCampBonus] restore failed (" + e.GetType().Name + ")"); }
        }

        private static object ActivateCamp(object self, object data)
        {
            var res = _getActivateCamp?.Obf_HuA(self, data);
            object camp = res != null && res.Length > 0 ? res[0] : null;
            if (Overrides.Count > 0 && _param != null)
            {
                try
                {
                    long id = LuaPatches.ToLong(camp);
                    _param.Obf_luA<string, object>(Field, Overrides.ContainsKey(id) ? (object)TableFor(id) : _original);
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[Ro3Emu.PetCampBonus] faction bonus not set (" + e.GetType().Name + ": " + e.Message + ")");
                }
            }
            return camp;
        }

        /// <summary>The faction's entries as the client's own row holds them: {{attribute, value}, ...}.</summary>
        private static Obf_R.Obf_ff TableFor(long camp)
        {
            if (Tables.TryGetValue(camp, out var cached)) return cached;
            var table = NewTable();
            int i = 1;
            foreach (var entry in Overrides[camp])
            {
                var pair = NewTable();
                pair.Obf_luA<long, object>(1, entry.Key);
                pair.Obf_luA<long, object>(2, entry.Value);
                table.Obf_luA<long, object>(i++, pair);
            }
            Tables[camp] = table;
            return table;
        }

        /// <summary>A new Lua table: table.pack() without its count fields (n, and this client's __paramslen).</summary>
        private static Obf_R.Obf_ff NewTable()
        {
            var table = (Obf_R.Obf_ff)_global.Obf_LuA<Obf_R.Obf_Ef>("table.pack").Obf_HuA()[0];
            var rawset = _global.Obf_LuA<Obf_R.Obf_Ef>("rawset");
            rawset.Obf_HuA(table, "n", null);
            rawset.Obf_HuA(table, "__paramslen", null);
            return table;
        }
    }
}
