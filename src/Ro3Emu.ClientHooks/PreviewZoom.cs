using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;

namespace Ro3Emu.ClientHooks
{
    /// <summary>
    /// The wheel over a list no longer zooms the 3D preview. UIModelRenderManager.Update reads Input.mouseScrollDelta whenever
    /// the model camera is on and never looks at the pointer, while the UI sends the same wheel to the list under it, so in
    /// the wardrobe scrolling the mounts also moves the camera. Update only moves it within GetCameraMaxNearOffset and
    /// GetCameraMaxFarOffset, two delegates that LC_UIModelManager sets, so these are wrapped: over anything that takes a scroll
    /// event neither limit allows a step. Everywhere else, the preview itself included, they answer as before.
    /// The world camera has the same gap: MyInput zooms it unless its input module's last raycast hit the UI, and that
    /// raycast misses the HUD quest tracker, so scrolling the quest list also zoomed the camera. Its zoom delegate
    /// (MyInput's Action&lt;float, bool&gt;, set from Lua) is wrapped the same way: a wheel step over a scrollable list is dropped.
    /// </summary>
    internal static class PreviewZoom
    {
        // Update tests delta + z <= near and delta + z >= -far; no camera offset gets anywhere near this.
        private const int NoStep = -100000;

        private static UIModelRenderManager _manager;
        private static UIModelRenderManager.GetCameraMaxOffset _near, _far;
        // One instance each: Tick compares against it to see whether Lua has set the delegate anew.
        private static readonly UIModelRenderManager.GetCameraMaxOffset NearWrapper = Near, FarWrapper = Far;
        private static Action<float, bool> _worldZoom;
        private static readonly Action<float, bool> WorldZoomWrapper = WorldZoom;
        private static readonly List<RaycastResult> Hits = new List<RaycastResult>();
        private static int _checkedFrame = -1;
        private static bool _overScrollable;

        /// <summary>From UiTweaks.Tick; wraps again when Lua sets the delegates anew (a recreated LuaEnv).</summary>
        internal static void Tick()
        {
            if (MyInput.Obf_Wj != null && MyInput.Obf_Wj != WorldZoomWrapper)
            {
                _worldZoom = MyInput.Obf_Wj;
                MyInput.Obf_Wj = WorldZoomWrapper;
            }
            // Not .Instance: SingletonMonoBehaviour creates an empty manager when the game has not made its own yet.
            if (_manager == null) _manager = UnityEngine.Object.FindObjectOfType<UIModelRenderManager>();
            if (_manager == null) return;
            if (_manager.GetCameraMaxNearOffset != null && _manager.GetCameraMaxNearOffset != NearWrapper)
            {
                _near = _manager.GetCameraMaxNearOffset;
                _manager.GetCameraMaxNearOffset = NearWrapper;
            }
            if (_manager.GetCameraMaxFarOffset != null && _manager.GetCameraMaxFarOffset != FarWrapper)
            {
                _far = _manager.GetCameraMaxFarOffset;
                _manager.GetCameraMaxFarOffset = FarWrapper;
            }
        }

        private static int Near() => OverScrollable() ? NoStep : _near?.Invoke() ?? 0;

        private static int Far() => OverScrollable() ? NoStep : _far?.Invoke() ?? 0;

        /// <summary>Only a wheel step is dropped: the same delegate also takes the keyboard and touchpad zoom.</summary>
        private static void WorldZoom(float delta, bool apply)
        {
            if (Input.mouseScrollDelta.y != 0 && OverScrollable()) return;
            _worldZoom?.Invoke(delta, apply);
        }

        /// <summary>
        /// The HUD quest tracker scrolls but no raycast reaches it (EventSystem.RaycastAll returns nothing over it, and
        /// neither does MyInput's own UI check), so an active ScrollRect whose rectangle holds the pointer counts as well.
        /// </summary>
        private static bool UnderScrollRect(Vector2 screen)
        {
            foreach (var rect in UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.ScrollRect>())
            {
                if (!rect.isActiveAndEnabled || !Shown(rect, out var camera)) continue;
                var area = rect.viewport != null ? rect.viewport : (RectTransform)rect.transform;
                if (RectTransformUtility.RectangleContainsScreenPoint(area, screen, camera)) return true;
            }
            return false;
        }

        /// <summary>
        /// Is the list on screen, and through which camera? The root canvas holds the camera (a nested one's worldCamera is
        /// null); a world-space list is not HUD; a layer Lua_UIPanelBase.SetRenderVisible hides keeps its objects active and
        /// moves its canvas to planeDistance -10000; a faded or click-through CanvasGroup hides a panel too.
        /// </summary>
        private static bool Shown(Component rect, out Camera camera)
        {
            camera = null;
            var canvas = rect.GetComponentInParent<Canvas>();
            if (canvas == null || !canvas.enabled) return false;
            var root = canvas.rootCanvas;
            if (!root.enabled || root.renderMode == RenderMode.WorldSpace) return false;
            if (root.renderMode == RenderMode.ScreenSpaceCamera)
            {
                if (root.planeDistance < 0f) return false;
                camera = root.worldCamera;
            }
            for (var t = rect.transform; t != null; t = t.parent)
            {
                var group = t.GetComponent<CanvasGroup>();
                if (group == null) continue;
                if (group.alpha <= 0f || !group.blocksRaycasts) return false;
                if (group.ignoreParentGroups) break;
            }
            return true;
        }

        /// <summary>The same hit the input module sends the scroll event to; only asked on a frame with a wheel step.</summary>
        private static bool OverScrollable()
        {
            if (_checkedFrame == Time.frameCount) return _overScrollable;
            _checkedFrame = Time.frameCount;
            _overScrollable = false;
            try
            {
                var events = EventSystem.current;
                if (events == null) return false;
                Hits.Clear();
                events.RaycastAll(new PointerEventData(events) { position = Input.mousePosition }, Hits);
                _overScrollable = Hits.Count > 0 && ExecuteEvents.GetEventHandler<IScrollHandler>(Hits[0].gameObject) != null
                    || Hits.Count == 0 && UnderScrollRect(Input.mousePosition);
            }
            catch (Exception e) { Debug.LogWarning("[Ro3Emu.PreviewZoom] " + e.GetType().Name + ": " + e.Message); }
            return _overScrollable;
        }
    }
}
