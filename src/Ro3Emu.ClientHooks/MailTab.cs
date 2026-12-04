using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Ro3Emu.ClientHooks
{
    /// <summary>
    /// Makes mail reachable on PC. On PC this client's main social widget (UI_Sys_Main_MailWidgetCtrl) never asks for the
    /// mail list (_refreshMailInfo) and always hides its envelope (_refreshMailUIShow), so letters can never be read. Both
    /// are wrapped in PC mode only: the list is requested (_tryGetMailInfo) and a mail icon is placed beside the friend icon
    /// (MailIcon: the envelope's own sprite, a "Mail" tooltip, a red count of letters that are unread or hold unclaimed
    /// items, pulsing only while there are any). Clicking it opens UINames.UI_Sys_MailPanel, which the client maps to its PC
    /// mailbox window. The social button keeps opening Friends. Everything stays hidden while function 47 (Mail) is closed.
    /// Logged as "[Ro3Emu.MailTab]".
    /// </summary>
    internal static class MailTab
    {
        private const long MailFunction = 47; // enum_FunctionType.MailNew, FunctionConfig 47 "Mail"
        private const float EnvelopeRight = 1.45f, EnvelopeUp = 0.5f; // beside the friend icon, in envelope sizes

        public delegate void OpenMethod(Obf_R.Obf_ff self, object a, object b, object c);

        // Kept alive here: Lua holds the pushed delegates only weakly through xLua's object pool.
        private static readonly OpenMethod InfoWrapper = OnMailInfo, ShowWrapper = OnMailShow;
        private static MailIcon _icon;
        private static Obf_R.Obf_Ef _next;
        private static Obf_R.Obf_Ef _info, _show;
        private static Obf_R.Obf_ff _mail;
        private static Obf_R.Obf_ff _global;
        private static Obf_R.Obf_Ef _isOpen;
        private static Sprite _dot;
        private static int _logs, _pending;
        private static bool _inShow;

        /// <summary>From LuaPatches.Tick, once per LuaEnv. A new LuaEnv brings a new HUD, so nothing of the last one is kept;
        /// a failure here leaves the mail as the client has it and never stops the hooks installed after this one.</summary>
        internal static void Install(LA_LuaManager manager, Obf_R.Obf_ff global, Obf_R.Obf_ff functionHelper)
        {
            if (_icon != null) UnityEngine.Object.Destroy(_icon.gameObject);
            _icon = null; _next = null; _info = null; _show = null; _mail = null; _isOpen = null; _pending = 0; _inShow = false; _logs = 0;
            _global = global;
            try
            {
                _next = global?.Obf_RuA<Obf_R.Obf_Ef>("next");
                // Read now, while it is still the Lua function: a hook that later replaces CheckFunctionIsOpen with a C#
                // delegate would make it unreadable as a Lua function ("Specified cast is not valid").
                try { _isOpen = functionHelper?.Obf_RuA<Obf_R.Obf_Ef>("CheckFunctionIsOpen"); }
                catch (InvalidCastException) { _isOpen = null; }
                // The envelope beside the friend icon (View.m_kIMG_Envelope): on PC _refreshMailInfo never asks for the
                // mail list (_tryGetMailInfo) and _refreshMailUIShow always hides the envelope. Both are wrapped to do what
                // the other modes do (inferred for PC from the mobile branch of the same functions).
                var widget = LuaPatches.Module(manager, global, "ui_sys_main_mailwidgetctrl");
                _mail = LuaPatches.Module(manager, global, "lc_dal_mail");
                _info = widget?.Obf_RuA<Obf_R.Obf_Ef>("_refreshMailInfo");
                _show = widget?.Obf_RuA<Obf_R.Obf_Ef>("_refreshMailUIShow");
                if (_info != null) widget.Obf_luA<string, OpenMethod>("_refreshMailInfo", InfoWrapper);
                if (_show != null) widget.Obf_luA<string, OpenMethod>("_refreshMailUIShow", ShowWrapper);
                Debug.Log("[Ro3Emu.MailTab] mail envelope " + (_info != null && _show != null && _mail != null && _isOpen != null ? "on" : "parts missing"));
            }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.MailTab] not installed: " + e.Message); }
        }

        /// <summary>LC_OperationModeManager:GetUIModeType() == enum_GameOperatingMode.PCMode, the client's own PC check
        /// (UI_Sys_Main_MailWidgetCtrl takes its PC branches on it).</summary>
        private static bool PcMode()
        {
            var manager = _global?.Obf_RuA<Obf_R.Obf_ff>("LC_OperationModeManager");
            object mode = First(manager?.Obf_RuA<Obf_R.Obf_Ef>("GetUIModeType")?.Obf_HuA(manager));
            object pc = _global?.Obf_LuA<object>("enum_GameOperatingMode.PCMode");
            return mode != null && pc != null && LuaPatches.ToLong(mode) == LuaPatches.ToLong(pc);
        }

        /// <summary>Opens the client's mailbox: Lua_UIManagerNewIns:OpenOrClosePanel(UILayers.WINDOW, UINames.UI_Sys_MailPanel).
        /// Lua_UIPrefabConfig maps ui_sys_mailpanel to ui_sys_mailwindow in PCMode (the PC mail list and content).</summary>
        internal static void OpenMailbox()
        {
            try
            {
                if (!MailOpen()) { Log("mailbox closed: function 47 is not open"); return; }
                var ui = _global?.Obf_RuA<Obf_R.Obf_ff>("Lua_UIManagerNewIns");
                var toggle = ui?.Obf_RuA<Obf_R.Obf_Ef>("OpenOrClosePanel");
                object layer = _global?.Obf_LuA<object>("UILayers.WINDOW");
                object panel = _global?.Obf_LuA<object>("UINames.UI_Sys_MailPanel");
                if (toggle == null || layer == null || panel == null)
                {
                    Log("mailbox not opened (UI manager " + (toggle != null) + ", layer " + layer + ", UI_Sys_MailPanel " + panel + ")");
                    return;
                }
                toggle.Obf_HuA(ui, layer, panel);
                Log("mailbox opened");
            }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.MailTab] mailbox failed: " + e.Message); }
        }

        /// <summary>LC_FunctionHelper.CheckFunctionIsOpen(47); closed when it could not be read at install.</summary>
        private static bool MailOpen()
        {
            var open = _isOpen?.Obf_HuA(MailFunction, false);
            return open != null && open.Length > 0 && open[0] is bool on && on;
        }

        /// <summary>After the original (which on PC only shows the button, m_kOpenFunction): the same refresh as
        /// OnMailShow, so mail marked new while function 47 was closed is fetched when it opens again.</summary>
        private static void OnMailInfo(Obf_R.Obf_ff self, object a, object b, object c)
        {
            _info?.Obf_HuA(self, a, b, c);
            Refresh(self);
        }

        /// <summary>After the original (m_kGetMailsInfo, m_kMailReqInfo): show the icon and its count.</summary>
        private static void OnMailShow(Obf_R.Obf_ff self, object a, object b, object c)
        {
            _show?.Obf_HuA(self, a, b, c);
            Refresh(self);
        }

        /// <summary>PC mode with function 47 open: fetch the categories marked new, show the icon, count. Otherwise the
        /// icon hides (mobile mode keeps the client's own envelope). A fetch refreshes this widget synchronously
        /// (ChangeMailIsNewType updates MailReqInfo), so a refresh inside one does nothing.</summary>
        private static void Refresh(Obf_R.Obf_ff self)
        {
            if (_inShow) return;
            _inShow = true;
            try
            {
                if (self == null || !PcMode() || !MailOpen()) { HideIcon(); return; }
                FetchNewCategories();
                ShowIcon(self);
                int pending = PendingMail();
                if (pending >= 0) _pending = pending;
            }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.MailTab] refresh failed: " + e.Message); }
            finally { _inShow = false; }
        }

        /// <summary>Mail that arrives while online only marks its category new (LC_DAL_Mail._notifyNewMail /
        /// _notifyGroupMail set m_kMailTypeIsNewMap[category] = 0; login starts System and Guild at 0). The client fetches
        /// it when its mail panel is open (UI_Sys_MailPanelModel._refreshMailReqInfo: every category not -1), or once on
        /// mobile (_tryGetMailInfo). With the mailbox closed the PC icon would miss it, so each category still at 0 is
        /// fetched here through SendReqMailsInfoByCategory, which sets it to -1. Not through GetMailTypeIsNew: that is
        /// true for -1 as well (not not value). Each mark is read again right before its request, since the previous
        /// request may have let the open mail panel fetch it already. A group mail's SyncGroupMail is left to the
        /// panel, as in the client (inferred: this server lists group mail with the categories).</summary>
        private static void FetchNewCategories()
        {
            var info = First(_mail?.Obf_RuA<Obf_R.Obf_Ef>("GetMailReqInfo")?.Obf_HuA()) as Obf_R.Obf_ff;
            var marks = info?.Obf_RuA<Obf_R.Obf_ff>("m_kMailTypeIsNewMap");
            var request = _mail?.Obf_RuA<Obf_R.Obf_Ef>("SendReqMailsInfoByCategory");
            if (marks == null || request == null || _next == null) return;
            foreach (var (category, _) in Pairs(marks))
            {
                var live = First(_mail.Obf_RuA<Obf_R.Obf_Ef>("GetMailReqInfo")?.Obf_HuA()) as Obf_R.Obf_ff;
                object mark = live?.Obf_RuA<Obf_R.Obf_ff>("m_kMailTypeIsNewMap")?.Obf_ruA<object, object>(category);
                if (mark != null && LuaPatches.ToLong(mark) == 0) request.Obf_HuA(category);
            }
        }

        private static void HideIcon()
        {
            if (_icon != null) _icon.gameObject.SetActive(false);
        }

        /// <summary>The mail icon beside the friend icon. The client's own envelope (View.m_kIMG_Envelope) sits inside the
        /// social button as a badge on the friend icon, so hovering it highlighted Friends and showed the Friends tooltip.
        /// It stays hidden; a separate icon with the envelope's sprite is placed beside the button instead (MailIcon), with
        /// its own click, a "Mail" tooltip and a red count of new letters (inferred layout: the PC client has none).</summary>
        private static void ShowIcon(Obf_R.Obf_ff self)
        {
            object envelope = self.Obf_LuA<object>("View.m_kIMG_Envelope");
            if (envelope == null || _mail == null) return;
            Invoke(envelope, "SwitchImageSprite", 1); // the "new mail" envelope (the mobile branch's unread sprite)
            Invoke(envelope, "SetActive", false);
            var source = GameObjectOf(envelope)?.transform as RectTransform;
            var button = GameObjectOf(self.Obf_LuA<object>("View.m_kBTN_Mail"))?.transform;
            if (source == null || button == null || button.parent == null) { Log("mail icon parts missing"); return; }
            // The widget is an Adaptation widget: a mode switch shows another instance and pools the old one, so an icon
            // made for another instance is replaced rather than shown inside the pool.
            if (_icon != null && _icon.BelongsTo(source, button.parent)) { _icon.gameObject.SetActive(true); return; }
            if (_icon != null) UnityEngine.Object.Destroy(_icon.gameObject);
            if (_dot == null || _dot.texture == null) _dot = Circle();
            _icon = MailIcon.Create(source, button, _dot);
            Log("mail icon placed beside the friend icon");
        }

        /// <summary>A smooth white disc (tinted red for the badge), drawn once per process and kept through
        /// Resources.UnloadUnusedAssets.</summary>
        private static Sprite Circle()
        {
            const int size = 64;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            { filterMode = FilterMode.Bilinear, hideFlags = HideFlags.DontUnloadUnusedAsset };
            var pixels = new Color32[size * size];
            float r = size / 2f;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float d = Mathf.Sqrt((x + 0.5f - r) * (x + 0.5f - r) + (y + 0.5f - r) * (y + 0.5f - r));
                    pixels[y * size + x] = new Color32(255, 255, 255, (byte)(Mathf.Clamp01(r - d) * 255f));
                }
            texture.SetPixels32(pixels);
            texture.Apply();
            var sprite = Sprite.Create(texture, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
            sprite.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return sprite;
        }

        private static GameObject GameObjectOf(object value)
        {
            if (value is GameObject go) return go;
            if (value is Component c) return c.gameObject;
            if (value is Obf_R.Obf_ff table)
            {
                object inner = table.Obf_RuA<object>("gameObject");
                return inner as GameObject ?? (inner as Component)?.gameObject;
            }
            return null;
        }

        /// <summary>Letters the client counts as new (LC_DAL_Mail.GetHasNotReadMail): not read, or with items not yet
        /// claimed (bHasItems and not bIsProcessed). Read from LC_AssetManager "GetMailsInfo".kMailLists; -1 if unreadable.</summary>
        internal static int PendingMail()
        {
            try
            {
                var location = _global?.Obf_RuA<Obf_R.Obf_ff>("ServerLocation");
                var manager = First(location?.Obf_RuA<Obf_R.Obf_Ef>("GetServer")?.Obf_HuA(location, "LC_AssetManager")) as Obf_R.Obf_ff;
                var info = First(manager?.Obf_RuA<Obf_R.Obf_Ef>("GetAssetData")?.Obf_HuA(manager, "GetMailsInfo")) as Obf_R.Obf_ff;
                var lists = info?.Obf_RuA<Obf_R.Obf_ff>("kMailLists");
                if (lists == null || _next == null) return 0;
                int count = 0;
                foreach (var (_, list) in Pairs(lists))
                {
                    if (!(list is Obf_R.Obf_ff letters)) continue;
                    foreach (var (_, value) in Pairs(letters))
                    {
                        if (!(value is Obf_R.Obf_ff letter)) continue;
                        bool read = letter.Obf_RuA<object>("bIsRead") is bool r && r;
                        bool items = letter.Obf_RuA<object>("bHasItems") is bool h && h;
                        bool claimed = letter.Obf_RuA<object>("bIsProcessed") is bool c && c;
                        if (!read || (items && !claimed)) count++;
                    }
                }
                return count;
            }
            catch (Exception e) { Log("mail count failed: " + e.Message); return -1; }
        }

        private static List<(object, object)> Pairs(Obf_R.Obf_ff table)
        {
            var list = new List<(object, object)>();
            object key = null;
            while (list.Count < 1000)
            {
                var r = _next.Obf_HuA(table, key);
                if (r == null || r.Length == 0 || r[0] == null) break;
                key = r[0];
                list.Add((key, r.Length > 1 ? r[1] : null));
            }
            return list;
        }

        private static object First(object[] values) => values != null && values.Length > 0 ? values[0] : null;

        /// <summary>The PC mail icon: the envelope sprite beside the social button, pulsing with a red count while there are
        /// new letters, still with none; click opens the mailbox, hover shows "Mail".</summary>
        private sealed class MailIcon : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
        {
            private RectTransform _source;
            private Transform _holder; // Mail_RTransform, the widget part whose hover shows the Friends tooltip; null if absent
            private GameObject _badge, _tip;
            private TextMeshProUGUI _count, _tipLabel;
            private Image _image;
            private Vector3 _scale = Vector3.one;
            private bool _logged;
            private Matrix4x4 _lastMatrix;
            private Vector3 _lastParentScale;
            private Vector2 _lastSize;
            private int _shown;
            private float _nextCount;

            internal bool BelongsTo(RectTransform source, Transform parent) => _source == source && transform.parent == parent;

            internal static MailIcon Create(RectTransform source, Transform button, Sprite dot)
            {
                var go = new GameObject("Ro3Emu_MailIcon", typeof(RectTransform));
                go.layer = button.gameObject.layer;
                // Inside the social widget, beside the social button (outside the widget the client does not draw it).
                go.transform.SetParent(button.parent, false);
                go.transform.SetSiblingIndex(button.GetSiblingIndex() + 1);
                Transform holder = button;
                while (holder != null && holder.name != "Mail_RTransform") holder = holder.parent;
                var image = go.AddComponent<Image>();
                var sourceImage = source.GetComponent<Image>();
                image.sprite = sourceImage != null ? sourceImage.sprite : null;
                image.preserveAspect = true;
                image.raycastTarget = true;
                image.enabled = false; // until placed: a fresh RectTransform would show it at 100x100 in the parent's centre
                // A real Button, like the game's own (PassButton clones one): the client's input only clicks objects that
                // take the press too; a bare IPointerClickHandler on this icon never received its clicks.
                var click = go.AddComponent<Button>();
                click.transition = Selectable.Transition.None;
                click.onClick.AddListener(OpenMailbox);
                var icon = go.AddComponent<MailIcon>();
                icon._source = source;
                icon._holder = holder;
                icon._image = image;
                TMP_FontAsset font = null;
                foreach (var text in (holder ?? button.parent).GetComponentsInChildren<TMP_Text>(true)) if (text.font != null) { font = text.font; break; }
                icon.Build(font, dot);
                return icon;
            }

            private void Build(TMP_FontAsset font, Sprite dot)
            {
                // A bubble on the icon's top right corner, mostly outside it (centre on the corner, nudged out).
                _badge = Child("Badge", new Vector2(1f, 1f), new Vector2(0.5f, 0.5f), new Color(0.86f, 0.1f, 0.1f, 1f), dot);
                _count = Label(_badge.transform, font, "");
                _badge.SetActive(false);
                _tip = Child("Tip", new Vector2(0.5f, 1f), new Vector2(0.5f, 0f), new Color(0f, 0f, 0f, 0.8f), null);
                _tipLabel = Label(_tip.transform, font, "Mail");
                _tip.SetActive(false);
            }

            private GameObject Child(string name, Vector2 anchor, Vector2 pivot, Color color, Sprite sprite)
            {
                var go = new GameObject(name, typeof(RectTransform));
                go.layer = gameObject.layer;
                var rect = (RectTransform)go.transform;
                rect.SetParent(transform, false);
                rect.anchorMin = rect.anchorMax = anchor;
                rect.pivot = pivot;
                var image = go.AddComponent<Image>();
                image.sprite = sprite;
                image.color = color;
                image.raycastTarget = false;
                return go;
            }

            private static TextMeshProUGUI Label(Transform parent, TMP_FontAsset font, string text)
            {
                var go = new GameObject("Text", typeof(RectTransform));
                go.layer = parent.gameObject.layer;
                var rect = (RectTransform)go.transform;
                rect.SetParent(parent, false);
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = rect.offsetMax = Vector2.zero;
                var label = go.AddComponent<TextMeshProUGUI>();
                if (font != null) label.font = font;
                label.text = text;
                label.color = Color.white;
                label.alignment = TextAlignmentOptions.Center;
                label.raycastTarget = false;
                return label;
            }

            /// <summary>Follows the client's (hidden) envelope every frame: the same size and scale, beside the friend icon
            /// (right by EnvelopeRight and up by EnvelopeUp envelope sizes from the envelope's badge spot), so the HUD's
            /// scale-in and mode-switch animations, window resizes and canvas rescales carry it along. False while the
            /// envelope has no size or a zero scale (that would divide by zero).</summary>
            private bool Place()
            {
                var parent = transform.parent;
                if (_source == null || parent == null || _badge == null || _count == null || _tip == null) return false;
                var size = _source.rect.size;
                var parentScale = parent.lossyScale;
                var sourceScale = _source.lossyScale;
                if (size.x <= 0f || size.y <= 0f || Mathf.Abs(parentScale.x) < 1e-4f || Mathf.Abs(parentScale.y) < 1e-4f
                    || Mathf.Abs(sourceScale.x) < 1e-4f || Mathf.Abs(sourceScale.y) < 1e-4f) return false;
                // Written only when something moved, so a still HUD does not dirty its canvas every frame.
                var matrix = _source.localToWorldMatrix;
                if (_logged && matrix == _lastMatrix && parentScale == _lastParentScale && size == _lastSize) return true;
                _lastMatrix = matrix; _lastParentScale = parentScale; _lastSize = size;
                var rect = (RectTransform)transform;
                rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = size;
                _scale = new Vector3(sourceScale.x / parentScale.x, sourceScale.y / parentScale.y, 1f);
                transform.localScale = _scale;
                var centre = _source.TransformPoint(_source.rect.center);
                transform.position = centre + _source.TransformVector(new Vector3(size.x * EnvelopeRight, size.y * EnvelopeUp, 0f));
                float badge = size.y * 0.7f;
                var badgeRect = (RectTransform)_badge.transform;
                badgeRect.sizeDelta = new Vector2(badge, badge);
                badgeRect.anchoredPosition = new Vector2(badge * 0.3f, badge * 0.3f);
                _count.fontSize = badge * 0.7f;
                _badge.transform.SetAsLastSibling();
                var tipRect = (RectTransform)_tip.transform;
                tipRect.sizeDelta = new Vector2(size.y * 1.9f, size.y * 0.8f);
                tipRect.anchoredPosition = new Vector2(0f, size.y * 0.15f);
                if (_tipLabel != null) _tipLabel.fontSize = size.y * 0.5f;
                if (!_logged) Log("mail icon at " + transform.position + " size " + size + " scale " + _scale);
                _logged = true;
                return true;
            }

            private void LateUpdate()
            {
                try
                {
                    bool placed = Place();
                    if (_image != null) _image.enabled = placed;
                    if (!placed) { if (_badge != null) _badge.SetActive(false); return; }
                    // The count comes from the widget's refreshes; a slow refresh catches a letter read elsewhere.
                    if (Time.unscaledTime >= _nextCount)
                    {
                        _nextCount = Time.unscaledTime + 5f;
                        int pending = PendingMail();
                        if (pending >= 0) _pending = pending;
                    }
                    if (_badge.activeSelf != _pending > 0) _badge.SetActive(_pending > 0);
                    if (_pending > 0 && _pending != _shown)
                        _count.text = _pending > 99 ? "99+" : _pending.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    _shown = _pending;
                    // Pulses only while there are new letters; still otherwise.
                    var scale = _pending > 0 ? _scale * (1f + 0.12f * Mathf.Abs(Mathf.Sin(Time.unscaledTime * 3f))) : _scale;
                    if (transform.localScale != scale) transform.localScale = scale;
                }
                catch (Exception e) { Log("mail icon update failed: " + e.Message); }
            }

            private readonly List<Behaviour> _muted = new List<Behaviour>();

            /// <summary>The widget shows its "Friends" tooltip on hover from a component between this icon and
            /// Mail_RTransform. Those hover handlers (not buttons) are switched off while the pointer is on the icon and back
            /// on when it leaves. Without Mail_RTransform above (another layout) nothing is muted.</summary>
            public void OnPointerEnter(PointerEventData eventData)
            {
                if (_tip != null) _tip.SetActive(true);
                Unmute();
                if (_holder == null) return;
                for (var t = transform.parent; t != null; t = t.parent)
                {
                    foreach (var b in t.GetComponents<MonoBehaviour>())
                        if (b != null && b.enabled && b is IPointerEnterHandler && !(b is Selectable)) { b.enabled = false; _muted.Add(b); }
                    if (t == _holder) break;
                }
            }

            public void OnPointerExit(PointerEventData eventData)
            {
                if (_tip != null) _tip.SetActive(false);
                Unmute();
            }

            private void OnDisable()
            {
                if (_tip != null) _tip.SetActive(false);
                Unmute();
            }

            private void Unmute()
            {
                foreach (var b in _muted) if (b != null) b.enabled = true;
                _muted.Clear();
            }
        }

        /// <summary>Calls a View member's method: a Lua table's field with self, or the C# component's method by name.</summary>
        private static void Invoke(object target, string method, object argument)
        {
            if (target is Obf_R.Obf_ff table) { table.Obf_RuA<Obf_R.Obf_Ef>(method)?.Obf_HuA(table, argument); return; }
            foreach (var m in target.GetType().GetMethods())
            {
                var p = m.GetParameters();
                if (m.Name != method || p.Length != 1) continue;
                object value = argument;
                if (p[0].ParameterType.IsEnum) value = Enum.ToObject(p[0].ParameterType, Convert.ToInt64(argument, System.Globalization.CultureInfo.InvariantCulture));
                else if (argument is IConvertible && p[0].ParameterType.IsPrimitive)
                    value = Convert.ChangeType(argument, p[0].ParameterType, System.Globalization.CultureInfo.InvariantCulture);
                if (value != null && !p[0].ParameterType.IsInstanceOfType(value)) continue;
                m.Invoke(target, new[] { value });
                return;
            }
            Log(method + " not found on " + target.GetType().Name);
        }

        private static void Log(string message)
        {
            if (_logs++ < 20) Debug.Log("[Ro3Emu.MailTab] " + message);
        }
    }
}
