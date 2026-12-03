using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Ro3Emu.ClientHooks
{
    /// <summary>
    /// Makes mail reachable on PC. On PC this client's main social widget
    /// (UI_Sys_Main_MailWidgetCtrl) never asks for the mail list (_refreshMailInfo) and always hides its envelope
    /// (_refreshMailUIShow), so letters can never be read. Both are wrapped: the list is requested (_tryGetMailInfo) and a
    /// mail icon is placed beside the friend icon (MailIcon: the envelope's own sprite, a "Mail" tooltip, a red count of
    /// letters that are unread or hold unclaimed items, pulsing only while there are any). Clicking it opens
    /// UINames.UI_Sys_MailPanel, which the client maps to its PC mailbox window. The social button keeps opening Friends.
    /// The PC social panel's Mail tab (UI_Sys_FriendPanelCtrl.OnOpen) is also shown if that panel is ever opened.
    /// Logged as "[Ro3Emu.MailTab]".
    /// </summary>
    internal static class MailTab
    {
        private const long MailFunction = 47; // enum_FunctionType.MailNew, FunctionConfig 47 "Mail"
        private const float EnvelopeRight = 1.45f, EnvelopeUp = 0.5f; // beside the friend icon, in envelope sizes

        public delegate void OpenMethod(Obf_R.Obf_ff self, object a, object b, object c);

        // Kept alive here: Lua holds the pushed delegates only weakly through xLua's object pool.
        private static readonly OpenMethod OpenWrapper = OnOpen;
        private static readonly OpenMethod InfoWrapper = OnMailInfo, ShowWrapper = OnMailShow;
        private static readonly LuaPatches.SelfMethod ClickWrapper = OnMailClick;
        private static Obf_R.Obf_Ef _click;
        private static RectTransform _envelope;
        private static MailIcon _icon;
        private static Obf_R.Obf_Ef _next;
        private static float _lastOpen = -10f;
        private static Obf_R.Obf_Ef _info, _show;
        private static Obf_R.Obf_ff _mail;
        private static Obf_R.Obf_ff _global;
        private static Obf_R.Obf_Ef _open, _isOpen;
        private static int _logs;

        /// <summary>From LuaPatches.Tick, once per LuaEnv.</summary>
        internal static void Install(LA_LuaManager manager, Obf_R.Obf_ff global, Obf_R.Obf_ff functionHelper)
        {
            _global = global;
            _next = global?.Obf_RuA<Obf_R.Obf_Ef>("next");
            // Read now, while it is still the Lua function: a hook that later replaces CheckFunctionIsOpen with a C# delegate
            // would make it unreadable as a Lua function ("Specified cast is not valid").
            try { _isOpen = functionHelper?.Obf_RuA<Obf_R.Obf_Ef>("CheckFunctionIsOpen"); }
            catch (InvalidCastException) { _isOpen = null; }
            var panel = LuaPatches.Module(manager, global, "ui_sys_friendpanelctrl");
            _open = panel?.Obf_RuA<Obf_R.Obf_Ef>("OnOpen");
            if (_open != null) panel.Obf_luA<string, OpenMethod>("OnOpen", OpenWrapper);
            // The main screen's Mail spot (Transf_Mid/LFunction/Mail_RTransform): on PC its _clickEvent opens UINames
            // UI_Sys_FriendPanel, which this client builds as the Friends window (Recent / Friends / Group Chat, no mail).
            var widget = LuaPatches.Module(manager, global, "ui_sys_main_mailwidgetctrl");
            // One button holds both icons: a click on the envelope opens the mailbox, any other click runs the
            // original (the Friends window) unchanged.
            _click = widget?.Obf_RuA<Obf_R.Obf_Ef>("_clickEvent");
            if (_click != null) widget.Obf_luA<string, LuaPatches.SelfMethod>("_clickEvent", ClickWrapper);
            // The envelope beside the friend icon (View.m_kIMG_Envelope): on PC _refreshMailInfo never asks for the mail
            // list (_tryGetMailInfo) and _refreshMailUIShow always hides the envelope. Both are wrapped to do what the
            // other modes do (inferred for PC from the mobile branch of the same functions).
            _mail = LuaPatches.Module(manager, global, "lc_dal_mail");
            _info = widget?.Obf_RuA<Obf_R.Obf_Ef>("_refreshMailInfo");
            _show = widget?.Obf_RuA<Obf_R.Obf_Ef>("_refreshMailUIShow");
            if (_info != null) widget.Obf_luA<string, OpenMethod>("_refreshMailInfo", InfoWrapper);
            if (_show != null) widget.Obf_luA<string, OpenMethod>("_refreshMailUIShow", ShowWrapper);
            Debug.Log("[Ro3Emu.MailTab] mail envelope " + (_info != null && _show != null && _mail != null ? "on" : "parts missing"));
            Debug.Log("[Ro3Emu.MailTab] FriendPanel.OnOpen " + (_open != null ? "wrapped" : "not found")
                + ", widget " + (widget != null ? "found" : "not found"));
        }

        /// <summary>The social button's click: on the envelope it opens the mailbox, anywhere else the original click runs
        /// (Friends). The envelope has no click of its own, so the button's press, highlight and sound stay the game's.</summary>
        private static void OnMailClick(Obf_R.Obf_ff self)
        {
            bool onEnvelope = false;
            try
            {
                if (_envelope != null && _envelope.gameObject.activeInHierarchy)
                {
                    var canvas = _envelope.GetComponentInParent<Canvas>();
                    var camera = canvas == null || canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.rootCanvas.worldCamera;
                    onEnvelope = RectTransformUtility.RectangleContainsScreenPoint(_envelope, Input.mousePosition, camera);
                }
            }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.MailTab] envelope check failed: " + e.Message); }
            if (onEnvelope) { OpenMailbox(); return; }
            _click?.Obf_HuA(self);
        }

        /// <summary>Opens the client's mailbox: Lua_UIManagerNewIns:OpenOrClosePanel(UILayers.WINDOW, UINames.UI_Sys_MailPanel).
        /// Lua_UIPrefabConfig maps ui_sys_mailpanel to ui_sys_mailwindow in PCMode (the PC mail list and content).</summary>
        internal static void OpenMailbox()
        {
            try
            {
                var ui = _global?.Obf_RuA<Obf_R.Obf_ff>("Lua_UIManagerNewIns");
                var toggle = ui?.Obf_RuA<Obf_R.Obf_Ef>("OpenOrClosePanel");
                object layer = _global?.Obf_LuA<object>("UILayers.WINDOW");
                object panel = _global?.Obf_LuA<object>("UINames.UI_Sys_MailPanel");
                if (toggle == null || layer == null || panel == null)
                {
                    Log("mailbox not opened (UI manager " + (toggle != null) + ", layer " + layer + ", UI_Sys_MailPanel " + panel + ")");
                    return;
                }
                // One click may reach both the mail icon and the social button under it: open (toggle) only once.
                if (Time.unscaledTime - _lastOpen < 0.4f) return;
                _lastOpen = Time.unscaledTime;
                toggle.Obf_HuA(ui, layer, panel);
                Log("mailbox opened");
            }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.MailTab] mailbox failed: " + e.Message); }
        }

        private static bool MailOpen()
        {
            var open = _isOpen?.Obf_HuA(MailFunction, false);
            return _isOpen == null || (open != null && open.Length > 0 && open[0] is bool on && on);
        }

        /// <summary>After the original (which on PC only shows the button): ask for the mail list, then show the envelope.</summary>
        private static void OnMailInfo(Obf_R.Obf_ff self, object a, object b, object c)
        {
            _info?.Obf_HuA(self, a, b, c);
            try
            {
                if (self == null || !MailOpen()) return;
                self.Obf_RuA<Obf_R.Obf_Ef>("_tryGetMailInfo")?.Obf_HuA(self);
                ShowEnvelope(self);
            }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.MailTab] mail info failed: " + e.Message); }
        }

        private static void OnMailShow(Obf_R.Obf_ff self, object a, object b, object c)
        {
            _show?.Obf_HuA(self, a, b, c);
            try { if (self != null && MailOpen()) ShowEnvelope(self); }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.MailTab] envelope failed: " + e.Message); }
        }

        /// <summary>The mail icon beside the friend icon. The client's own envelope (View.m_kIMG_Envelope) sits inside the
        /// social button as a badge on the friend icon, so hovering it highlighted Friends and showed the Friends tooltip.
        /// It stays hidden; a separate icon with the envelope's sprite is placed beside the button instead (MailIcon), with
        /// its own click, a "Mail" tooltip and a red count of new letters (inferred layout: the PC client has none).</summary>
        private static void ShowEnvelope(Obf_R.Obf_ff self)
        {
            object envelope = self.Obf_LuA<object>("View.m_kIMG_Envelope");
            if (envelope == null || _mail == null) return;
            Invoke(envelope, "SwitchImageSprite", 1); // the "new mail" envelope (the mobile branch's unread sprite)
            Invoke(envelope, "SetActive", false);
            if (_icon != null) { _icon.gameObject.SetActive(true); return; }
            var source = GameObjectOf(envelope)?.transform as RectTransform;
            var button = GameObjectOf(self.Obf_LuA<object>("View.m_kBTN_Mail"))?.transform;
            if (source == null || button == null || button.parent == null) { Log("mail icon parts missing"); return; }
            _icon = MailIcon.Create(source, button);
            _envelope = _icon.transform as RectTransform;
            Log("mail icon placed beside the friend icon");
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
            private GameObject _badge, _tip;
            private TextMeshProUGUI _count;
            private Vector3 _scale = Vector3.one;
            private bool _placed;
            private float _nextCount;
            private int _pending;

            internal static MailIcon Create(RectTransform source, Transform button)
            {
                var go = new GameObject("Ro3Emu_MailIcon", typeof(RectTransform));
                go.layer = button.gameObject.layer;
                // Inside the social widget, beside the social button (outside the widget the client does not draw it).
                go.transform.SetParent(button.parent, false);
                go.transform.SetSiblingIndex(button.GetSiblingIndex() + 1);
                Transform holder = button;
                while (holder.parent != null && holder.name != "Mail_RTransform") holder = holder.parent;
                if (holder.parent == null) holder = button.parent;
                var image = go.AddComponent<Image>();
                var sourceImage = source.GetComponent<Image>();
                image.sprite = sourceImage != null ? sourceImage.sprite : null;
                image.preserveAspect = true;
                image.raycastTarget = true;
                // A real Button, like the game's own (PassButton clones one): the client's input only clicks objects that
                // take the press too; a bare IPointerClickHandler on this icon never received its clicks.
                var button2 = go.AddComponent<Button>();
                button2.transition = Selectable.Transition.None;
                button2.onClick.AddListener(OpenMailbox);
                var icon = go.AddComponent<MailIcon>();
                icon._source = source;
                var root = holder;
                TMP_FontAsset font = null;
                foreach (var text in root.GetComponentsInChildren<TMP_Text>(true)) if (text.font != null) { font = text.font; break; }
                icon.Build(font, Circle());
                return icon;
            }

            /// <summary>A smooth white disc (tinted red for the badge), drawn once.</summary>
            private static Sprite Circle()
            {
                const int size = 64;
                var texture = new Texture2D(size, size, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear };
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
                return Sprite.Create(texture, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
            }

            private void Build(TMP_FontAsset font, Sprite dot)
            {
                // A bubble on the icon's top right corner, mostly outside it (centre on the corner, nudged out).
                _badge = Child("Badge", new Vector2(1f, 1f), new Vector2(0.5f, 0.5f), new Color(0.86f, 0.1f, 0.1f, 1f), dot);
                _count = Label(_badge.transform, font, "");
                _badge.SetActive(false);
                _tip = Child("Tip", new Vector2(0.5f, 1f), new Vector2(0.5f, 0f), new Color(0f, 0f, 0f, 0.8f), null);
                Label(_tip.transform, font, "Mail");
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

            /// <summary>Placed once the layout has sized the client's envelope: the same size and scale, beside the friend
            /// icon (right by EnvelopeRight and up by EnvelopeUp envelope sizes from the envelope's badge spot).</summary>
            private bool Place()
            {
                var size = _source.rect.size;
                if (size.x <= 0f || size.y <= 0f) return false;
                var rect = (RectTransform)transform;
                rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = size;
                var parentScale = transform.parent.lossyScale;
                var sourceScale = _source.lossyScale;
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
                _tip.GetComponentInChildren<TextMeshProUGUI>(true).fontSize = size.y * 0.5f;
                Log("mail icon at " + transform.position + " size " + size + " scale " + _scale);
                return true;
            }

            private void LateUpdate()
            {
                if (!_placed) { if (_source == null || !(_placed = Place())) return; }
                if (Time.unscaledTime >= _nextCount)
                {
                    _nextCount = Time.unscaledTime + 1f;
                    _pending = PendingMail();
                    _badge.SetActive(_pending > 0);
                    if (_pending > 0) _count.text = _pending > 99 ? "99+" : _pending.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                // Pulses only while there are new letters; still otherwise.
                float pulse = _pending > 0 ? 1f + 0.12f * Mathf.Abs(Mathf.Sin(Time.unscaledTime * 3f)) : 1f;
                transform.localScale = _scale * pulse;
            }

            private readonly List<Behaviour> _muted = new List<Behaviour>();
            private bool _loggedMuted;

            /// <summary>The widget shows its "Friends" tooltip on hover from a component on one of this icon's parents
            /// (Root up to Mail_RTransform). Hover events reach this icon first, then its parents: the parents' hover
            /// handlers (not buttons) are switched off while the pointer is on the icon, and back on when it leaves.</summary>
            public void OnPointerEnter(PointerEventData eventData)
            {
                if (_tip != null) _tip.SetActive(true);
                Unmute();
                for (var t = transform.parent; t != null; t = t.parent)
                {
                    foreach (var b in t.GetComponents<MonoBehaviour>())
                        if (b != null && b.enabled && b is IPointerEnterHandler && !(b is Selectable)) { b.enabled = false; _muted.Add(b); }
                    if (t.name == "Mail_RTransform") break;
                }
                if (!_loggedMuted)
                {
                    _loggedMuted = true;
                    var names = new List<string>();
                    foreach (var b in _muted) names.Add(b.gameObject.name + "/" + b.GetType().Name);
                    Log("hover: muted " + (names.Count == 0 ? "nothing" : string.Join(", ", names)));
                }
            }

            public void OnPointerExit(PointerEventData eventData)
            {
                if (_tip != null) _tip.SetActive(false);
                Unmute();
            }

            private void OnDisable() => Unmute();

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

        private static void OnOpen(Obf_R.Obf_ff self, object a, object b, object c)
        {
            _open?.Obf_HuA(self, a, b, c);
            try { ShowMail(self); }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.MailTab] mail tab failed: " + e.Message); }
        }

        private static void ShowMail(Obf_R.Obf_ff self)
        {
            var global = _global;
            var view = self.Obf_RuA<Obf_R.Obf_ff>("View");
            var toggle = view?.Obf_RuA<Obf_R.Obf_ff>("m_kTOGGLE_Type2");
            var toggles = self.Obf_RuA<Obf_R.Obf_ff>("m_kPanelToggles");
            var select = self.Obf_RuA<Obf_R.Obf_Ef>("_onSelectPanel");
            var bind = global.Obf_LuA<Obf_R.Obf_Ef>("Bind");
            object index = global.Obf_LuA<object>("enum_MailPanel.Mail");
            if (toggle == null || toggles == null || select == null || bind == null || index == null)
            {
                Log("parts missing (toggle " + (toggle != null) + ", list " + (toggles != null) + ", select " + (select != null)
                    + ", Bind " + (bind != null) + ", index " + index + ")");
                return;
            }
            // LC_FunctionHelper.CheckFunctionIsOpen(id, showTip): false keeps its "closed" tip from popping up.
            var check = _isOpen;
            var open = check?.Obf_HuA(MailFunction, false);
            if (open != null && (open.Length == 0 || !(open[0] is bool on) || !on)) { Log("function 47 closed; tab stays hidden"); return; }
            toggles.Obf_luA<object, Obf_R.Obf_ff>(index, toggle);
            toggle.Obf_RuA<Obf_R.Obf_Ef>("SetActive")?.Obf_HuA(toggle, true);
            var bound = bind.Obf_HuA(self, select);
            if (bound != null && bound.Length > 0)
                toggle.Obf_RuA<Obf_R.Obf_Ef>("SetOnChanged")?.Obf_HuA(toggle, bound[0], index);
            Log("mail tab shown at index " + index);
        }

        private static void Log(string message)
        {
            if (_logs++ < 20) Debug.Log("[Ro3Emu.MailTab] " + message);
        }
    }
}
