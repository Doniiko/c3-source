// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;
using UnityEngine.InputSystem;
using C3UI.Controls;
using C3UI;

namespace C3Terrain
{
    [RequireComponent(typeof(Camera))]
    public sealed class C3TerrainCameraController : MonoBehaviour
    {
        private const float Dpi = 96f;
        private const float MillimetersPerInch = 25.4f;
        private const float SceneScaleY = 2f;
        private const float MiddleDragThreshold = 2f;
        internal const float MinimumHeight = 5f;
        // The original stops at OriginalHeight; the wheel and the keys go on
        // to twice that. Overviews and the arrival keep the original's.
        internal const float OriginalHeight = 125f;
        internal const float MaximumHeight = 2f * OriginalHeight;
        // Exponential approach rate toward the target pose, per second: the
        // camera's path depends on elapsed time, not on the frame rate.
        private const float Smoothing = 10f;
        private const float SmoothMoveDuration = 0.35f;
        private const float KeyZoomStepsPerSecond = 4f;
        // Degrees per backing pixel: a swipe travels farther than a mouse
        // drag for the same turn.
        private const float TouchpadOrbitSensitivity = 0.1f;
        // Degrees per mouse pixel for an Alt+middle drag about the ground.
        internal const float LookDegreesPerPixel = 0.4f;
        // The free camera's, as RTS free cameras turn: a drag across a
        // 1920-pixel screen turns about 135 degrees.
        internal const float FreeLookDegreesPerPixel = 0.07f;
        // Photo mode's arrow keys, degrees a second: slow enough to frame a shot.
        private const float PhotoTurnSpeed = 30f;
        // The original's camera, logged in its own game frame by frame.
        // Arrow keys and the screen's edges move it at once at a constant
        // speed that grows with its height, and it stops CoastSeconds after
        // the last of them. The factors are its scroll speed sliders times 4.
        internal const float CoastSeconds = 0.1f;
        private const float KeyScrollFactor = 2f;
        private const float EdgeScrollFactor = 2.72f;
        private const float ScrollSpeedAtGround = 2.916f;
        private const float ScrollSpeedPerHeight = 0.1046f;
        // A point pressed on the minimap: there at a constant speed, in this time.
        internal const float GlideDuration = 0.125f;
        // One wheel notch changes the height by this, at once.
        internal const float WheelHeightStep = 2f;
        // Above the original's height, where a step shows less.
        internal const float HighWheelHeightStep = 5f;
        private const float WindowsNotch = 120f;
        // A middle drag moves the camera one unit per this many pixels.
        internal const float DragPixelsAcross = 60f;
        internal const float DragPixelsAlong = 45f;
        // The bands along the screen's edges that scroll, and the corner
        // squares that scroll both ways.
        internal const float EdgeBand = 8f;
        internal const float EdgeCorner = 24f;
        // A turn released this close to the default heading settles on it.
        private const float HomeHeadingSnap = 10f;

        [SerializeField] private float moveSpeed = 45f;
        [SerializeField] private float fastMultiplier = 3f;
        [SerializeField] private float zoomSpeed = 18f;
        [SerializeField] private float keyRotationSpeed = 90f;
        // Narrow top edge-scroll band while a top menu bar is visible, so
        // pointing at the bar strip does not pan the camera.
        internal const float TopBarEdgePanSize = 2f;
        [SerializeField] private float orbitPlaneHeight;
        [SerializeField] private bool focalProjectionEnabled;
        [SerializeField] private float projectionFocalLength;
        [SerializeField] private float projectionDepthOfView;
        [SerializeField] private Vector3 defaultViewOffset;
        [SerializeField] private Quaternion defaultViewRotation;
        [SerializeField] private float defaultFocalLength;
        [SerializeField] private float defaultDepthOfView;
        [SerializeField] private Vector3 homePoint;

        // Where Home goes instead of the start view, while it names a point
        // (the editor's controlled side's start, C3EditorObjectTool).
        public System.Func<Vector3?>? Home { get; set; }

        private float pitch;
        private float yaw;
        private bool middleGesture;
        private bool middleDragging;
        private bool middleOrbitGesture;
        private Vector2 middlePressPosition;
        // Where the pointer was in the last frame of a middle drag.
        private Vector2 middleDragPosition;
        private Vector3 middleAnchorPoint;
        // Scrolling by keys and edges: its last velocity, and how long the
        // camera still coasts on it.
        private Vector3 scrollVelocity;
        private float coastLeft;
        private float orbitDistance;
        private Camera? targetCamera;
        private bool arriving;
        private bool hasApplicationFocus;
        private bool mouseWheelConsumed;
        private C3TouchpadInput touchpad = new();
        private C3Process? process;
        // Where the last smart zoom sent the camera, and whether that was the
        // overview: a second tap toggles only while the camera stays there.
        private Vector3 smartZoomTarget;
        private bool smartZoomOverview;
        // Keys, wheel, edge scrolling and smooth jumps move the target; the
        // camera eases toward it. A pose set from outside replaces it.
        private Vector3 targetPosition;
        private Quaternion targetRotation;
        private Vector3 appliedPosition;
        private Quaternion appliedRotation;
        private Vector3 smoothStartPosition;
        private Quaternion smoothStartRotation;
        private float smoothElapsed = SmoothMoveDuration;
        private float smoothDuration = SmoothMoveDuration;
        // At a constant speed, rather than easing in and out.
        private bool smoothLinear;

        private Camera TargetCamera =>
            targetCamera != null
                ? targetCamera
                : targetCamera = GetComponent<Camera>();

        // Input reads its camera speeds, edge scrolling and hotkeys from the
        // process; until then the camera only eases and follows outside moves.
        public void Initialize(C3Process process) => this.process = process;

        // touchpad: a test's, standing in for the trackpad library.
        internal void Initialize(C3Process process, C3TouchpadInput touchpad)
        {
            this.process = process;
            this.touchpad = touchpad;
        }

        private C3Settings Settings => Process.Settings;

        private C3Process Process => process ?? throw new System.InvalidOperationException(
            "The camera controller has no process.");

        public bool FocalProjectionEnabled => focalProjectionEnabled;
        // The free camera turns freely, in place, and climbs far higher; it
        // keeps FreeClearance above the ground under it and stays over the map
        // and FreeFocusMargin around it (the edge world).
        public bool Unrestricted
        {
            get => unrestricted;
            set
            {
                if (value) unrestricted = true;
                else if (unrestricted) RestrictToTerrain();
            }
        }

        private bool unrestricted;
        public float FreeFocusMargin { get; set; }
        internal const float FreeMaximumHeight = 4f * OriginalHeight;
        private const float FreeClearance = 3f;
        private float LowestHeight => !Unrestricted ? MinimumHeight
            : Ground != null ? Ground.Height(transform.position.x, transform.position.z) + FreeClearance
            : float.NegativeInfinity;
        private float HighestHeight => Unrestricted ? FreeMaximumHeight : MaximumHeight;

        // The pointer gate covers the mouse: wheel and drags over the
        // interface. Camera keys and edge scrolling answer to the keyboard
        // gate, so a click on the minimap leaves them working; edge scrolling
        // also waits for a drag on the interface to end.
        public System.Func<Vector2, bool>? IsInputBlocked { get; set; }

        // Interface that leaves the wheel and the middle button to the
        // camera: the minimap, unless it zooms itself.
        public System.Func<Vector2, bool>? IsCameraPointer { get; set; }

        public System.Func<bool>? IsKeyboardBlocked { get; set; }

        // The session's interface: an open modal stops the camera's input,
        // its pointer's drags and open editor menu stop edge scrolling, and
        // a visible top bar narrows the top edge-scroll band; none outside a session.
        public C3UI.C3SessionUi? Interface { get; set; }

        // While a replay follows a player's camera: a pointer resting at the
        // screen edge would otherwise end the follow by accident.
        public bool EdgeScrollingPaused { get; set; }

        // Where the pointer at the screen's edge scrolls to this frame: right
        // and up are 1, left and down -1; zero while it does not.
        public Vector2Int EdgeScroll { get; private set; }

        // While a client script holds the camera: it keeps the pose set from
        // outside, unclamped and uneased, reads no input, and the game's own
        // jumps (a group's key pressed twice, the minimap) leave it.
        public bool Scripted { get; set; }

        // Middle drags grab the terrain under the press; without it, the
        // plane at orbitPlaneHeight.
        public C3GroundProjection? Ground { get; set; }

        // The ground the view centres on stays inside these x/z bounds, the
        // playable map; the edge world is sized for what a view centred on
        // its edge can see.
        public Rect? FocusBounds { get; set; }

        internal float OrbitPlaneHeight => orbitPlaneHeight;

        public float ProjectionFocalLength => projectionFocalLength;

        public float ProjectionDepthOfView => projectionDepthOfView;

        internal Vector3 TargetPosition => targetPosition;

        // A world tool may own the wheel for the current frame.
        public void ConsumeMouseWheel() => mouseWheelConsumed = true;

        private void OnEnable()
        {
            hasApplicationFocus = Application.isFocused;
            targetCamera = GetComponent<Camera>();
            SyncTransform();
            ApplyFocalProjection();
        }

        private void OnPreCull()
        {
            ApplyFocalProjection();
        }

        internal void OnApplicationFocus(bool hasFocus)
        {
            hasApplicationFocus = hasFocus;
            ResetMiddleGesture();
            Snap(transform.position, transform.rotation);
            if (hasFocus)
            {
                return;
            }

            if (Keyboard.current != null)
            {
                InputSystem.ResetDevice(Keyboard.current);
            }

            if (Mouse.current != null)
            {
                InputSystem.ResetDevice(Mouse.current);
            }
        }

        public void SetFocalProjection(float focalLength, float depthOfView)
        {
            focalProjectionEnabled = true;
            projectionFocalLength = focalLength;
            projectionDepthOfView = depthOfView;
            ApplyFocalProjection();
        }

        public void RestoreFocalProjection(
            bool enabled,
            float focalLength,
            float depthOfView)
        {
            focalProjectionEnabled = enabled;
            projectionFocalLength = focalLength;
            projectionDepthOfView = depthOfView;
            ApplyFocalProjection();
        }

        // The screen height in pixels the projection is figured for, in place
        // of the camera's own: a followed player's, so a target of another
        // size shows the same view of the world, only sharper.
        public int? ProjectionHeight { get; set; }

        // height: the screen height to figure the view for, else the camera's;
        // the width keeps the camera's aspect.
        public static void ApplyFocalProjection(
            Camera camera,
            float focalLength,
            float depthOfView,
            int? height = null)
        {
            int cameraHeight = Mathf.Max(camera.pixelHeight, 1);
            int heightFigured = Mathf.Max(height ?? cameraHeight, 1);
            ApplyFocalProjection(camera, focalLength, depthOfView,
                Mathf.Max(Mathf.RoundToInt(camera.pixelWidth * (float)heightFigured / cameraHeight), 1), heightFigured);
        }

        private static void ApplyFocalProjection(
            Camera camera,
            float focalLength,
            float depthOfView,
            int width,
            int height)
        {
            camera.fieldOfView = 2f * Mathf.Atan(
                height * MillimetersPerInch /
                (4f * focalLength * Dpi * SceneScaleY)) *
                Mathf.Rad2Deg;
            camera.nearClipPlane = Mathf.Max(
                focalLength * 2f * Dpi /
                (MillimetersPerInch * Mathf.Max(width, height)),
                0.001f);
            camera.farClipPlane =
                camera.nearClipPlane + Mathf.Max(depthOfView, 1f);
        }

        public void SyncTransform()
        {
            SyncAngles();
            Snap(transform.position, transform.rotation);
        }

        internal void RestrictToTerrain()
        {
            unrestricted = false;
            Vector3 angles = transform.eulerAngles;
            float restrictedPitch = Mathf.Clamp(NormalizeAngle(angles.x), MinimumOrbitPitch(TargetCamera.fieldOfView), 89f);
            Quaternion rotation = Quaternion.Euler(restrictedPitch, angles.y, 0f);
            Vector3 position = transform.position;
            position.y = Mathf.Clamp(position.y, MinimumHeight, MaximumHeight);
            Snap(ClampFocus(position, rotation), rotation);
            SyncAngles();
        }

        private void SyncAngles()
        {
            Vector3 angles = transform.eulerAngles;
            pitch = NormalizeAngle(angles.x);
            yaw = NormalizeAngle(angles.y);
        }

        private void Snap(Vector3 position, Quaternion rotation)
        {
            smoothElapsed = smoothDuration;
            coastLeft = 0f;
            transform.SetPositionAndRotation(position, rotation);
            targetPosition = appliedPosition = position;
            targetRotation = appliedRotation = rotation;
        }

        private void SmoothMove(Vector3 position, Quaternion rotation, float duration = SmoothMoveDuration, bool linear = false)
        {
            smoothDuration = duration;
            smoothLinear = linear;
            coastLeft = 0f;
            smoothStartPosition = transform.position;
            smoothStartRotation = transform.rotation;
            targetPosition = position;
            targetRotation = rotation;
            smoothElapsed = 0f;
        }

        public void CaptureDefaultView()
        {
            Plane plane = new(Vector3.up, Vector3.up * orbitPlaneHeight);
            Ray ray = new(transform.position, transform.forward);
            if (!plane.Raycast(ray, out float distance))
            {
                return;
            }

            Vector3 target = ray.GetPoint(distance);
            homePoint = target;
            defaultViewOffset = transform.position - target;
            defaultViewRotation = transform.rotation;
            defaultFocalLength = projectionFocalLength;
            defaultDepthOfView = projectionDepthOfView;
        }

        public void ResetDefaultView(bool smooth = false)
        {
            if (defaultFocalLength <= 0f)
            {
                return;
            }

            Vector3 position = transform.position;
            Quaternion rotation = transform.rotation;
            Vector3 target = position - defaultViewOffset;
            Plane plane = new(Vector3.up, Vector3.up * orbitPlaneHeight);
            Ray ray = new(position, rotation * Vector3.forward);
            if (plane.Raycast(ray, out float distance))
            {
                target = ray.GetPoint(distance);
            }

            TargetCamera.orthographic = false;
            SetFocalProjection(defaultFocalLength, defaultDepthOfView);
            ResetMiddleGesture();
            if (smooth)
            {
                SmoothMove(target + defaultViewOffset, defaultViewRotation);
                return;
            }

            transform.SetPositionAndRotation(
                target + defaultViewOffset,
                defaultViewRotation);
            SyncTransform();
        }

        // A smooth jump eases there while the controller runs; a disabled
        // controller has no frames to ease in, so it jumps at once.
        public void CenterOnWorldPoint(
            Vector3 point,
            int mapWidth,
            int mapHeight,
            bool smooth = false, float duration = SmoothMoveDuration, bool linear = false)
        {
            if (mapWidth <= 0 || mapHeight <= 0 || Scripted)
            {
                return;
            }

            point.x = Mathf.Clamp(
                point.x,
                -mapWidth * 0.5f,
                mapWidth * 0.5f);
            point.z = Mathf.Clamp(
                point.z,
                -mapHeight * 0.5f,
                mapHeight * 0.5f);
            smooth &= isActiveAndEnabled && duration > 0f;
            Vector3 from = transform.position;
            Vector3 forward = transform.forward;
            if (forward.y >= -0.001f)
            {
                return;
            }

            Vector3 position = point - forward * ((point.y - from.y) / forward.y);
            position.y = from.y;
            if (smooth)
            {
                SmoothMove(position, transform.rotation, duration, linear);
            }
            else
            {
                Snap(position, transform.rotation);
            }
        }

        // To a point pressed on the minimap, as the original goes there. Asked
        // again on the way, as a drag does every frame, it sets off anew from
        // where it is, and so follows the pointer smoothly, close behind.
        public void GlideToWorldPoint(Vector3 point, int mapWidth, int mapHeight) =>
            CenterOnWorldPoint(point, mapWidth, mapHeight, smooth: true, GlideDuration, linear: true);

        // The camera holds the arrival's first view, without input, until
        // start completes: a multiplayer match arrives at its shared start.
        public async Task PlayArrivalAsync(Vector3 focusPoint, float duration, Task start,
            CancellationToken cancellationToken)
        {
            Vector3 destination = transform.position;
            float extraHeight = Mathf.Min(Mathf.Max(0, OriginalHeight - destination.y),
                Mathf.Max(0, destination.y - focusPoint.y) * 0.35f);
            Vector3 origin = destination - transform.forward * (extraHeight / Mathf.Max(0.001f, -transform.forward.y));
            arriving = true;
            ResetMiddleGesture();
            transform.position = origin;
            try
            {
                await start;
                double started = Time.realtimeSinceStartupAsDouble;
                float progress;
                do
                {
                    await Awaitable.NextFrameAsync(cancellationToken);
                    progress = Mathf.Clamp01((float)(Time.realtimeSinceStartupAsDouble - started) / duration);
                    float eased = 1 - Mathf.Pow(1 - progress, 3);
                    transform.position = Vector3.LerpUnclamped(origin, destination, eased);
                } while (progress < 1);
            }
            finally
            {
                if (this != null)
                {
                    transform.position = destination;
                    SyncTransform();
                    arriving = false;
                }
            }
        }

        // Unscaled, so a paused match still moves the camera; a fixed capture
        // clock (recording) replaces real time, which unscaled time ignores.
        internal void LateUpdate() =>
            Step(Time.captureDeltaTime > 0f ? Time.captureDeltaTime : Time.unscaledDeltaTime);

        // Offline scenarios step several ticks within one editor frame, so
        // they pass the tick's time rather than the frame's.
        internal void Step(float deltaTime)
        {
            ApplyFocalProjection();
            bool consumeMouseWheel = mouseWheelConsumed;
            mouseWheelConsumed = false;
            C3PointerGestures gestures = touchpad.Read(
                Mouse.current?.scroll.ReadValue() ?? Vector2.zero,
                Time.realtimeSinceStartupAsDouble, process?.Trackpad);
            if (transform.position != appliedPosition || transform.rotation != appliedRotation)
            {
                Snap(transform.position, transform.rotation);
            }

            EdgeScroll = Vector2Int.zero;
            if (arriving || Scripted)
            {
                return;
            }

            // A script's or a measurement's pointer needs no focus.
            if ((hasApplicationFocus || process?.InputFlow != null) && process != null)
            {
                ReadInput(deltaTime, consumeMouseWheel, gestures);
            }

            targetPosition = ClampFocus(targetPosition, targetRotation);

            float approach = 1f - Mathf.Exp(-Smoothing * deltaTime);
            Vector3 fromPosition = transform.position;
            Quaternion fromRotation = transform.rotation;
            if (smoothElapsed < smoothDuration)
            {
                smoothElapsed = Mathf.Min(smoothElapsed + deltaTime, smoothDuration);
                approach = smoothElapsed / smoothDuration;
                if (!smoothLinear) approach = Mathf.SmoothStep(0f, 1f, approach);
                fromPosition = smoothStartPosition;
                fromRotation = smoothStartRotation;
            }

            InterpolateOrbit(fromPosition, fromRotation, approach, out Vector3 position, out Quaternion rotation);
            position = ClampFocus(position, rotation);
            if ((position - targetPosition).sqrMagnitude < 0.000001f &&
                Quaternion.Angle(rotation, targetRotation) < 0.01f)
            {
                position = targetPosition;
                rotation = targetRotation;
            }

            bool turned = rotation != transform.rotation;
            transform.SetPositionAndRotation(position, rotation);
            appliedPosition = transform.position;
            appliedRotation = transform.rotation;
            if (turned)
            {
                SyncAngles();
            }
        }

        private void InterpolateOrbit(Vector3 fromPosition, Quaternion fromRotation, float progress,
            out Vector3 position, out Quaternion rotation)
        {
            Plane plane = new(Vector3.up, Vector3.up * orbitPlaneHeight);
            Ray from = new(fromPosition, fromRotation * Vector3.forward);
            Ray to = new(targetPosition, targetRotation * Vector3.forward);
            // The free camera turns in place: near the horizon the ground at
            // the centre of the view lies far off, and easing about it would
            // swing the camera across the map.
            if (Unrestricted || !plane.Raycast(from, out float fromDistance) || !plane.Raycast(to, out float toDistance))
            {
                // An externally supplied view may not look down at the ground.
                position = Vector3.Lerp(fromPosition, targetPosition, progress);
                rotation = Quaternion.Slerp(fromRotation, targetRotation, progress);
                return;
            }

            Vector3 focus = Vector3.Lerp(from.GetPoint(fromDistance), to.GetPoint(toDistance), progress);
            Vector3 fromAngles = fromRotation.eulerAngles;
            Vector3 toAngles = targetRotation.eulerAngles;
            rotation = Quaternion.Euler(
                Mathf.LerpAngle(fromAngles.x, toAngles.x, progress),
                Mathf.LerpAngle(fromAngles.y, toAngles.y, progress),
                0f);
            position = focus - rotation * Vector3.forward * Mathf.Lerp(fromDistance, toDistance, progress);
        }

        private void ReadInput(float deltaTime, bool consumeMouseWheel, C3PointerGestures gestures)
        {
            Keyboard keyboard = Keyboard.current;
            Mouse mouse = Mouse.current;
            float coast = coastLeft;
            coastLeft = 0f;
            if (Interface?.IsAnyModalOpen == true)
            {
                ResetMiddleGesture();
                return;
            }
            bool overInterface = mouse == null || IsInputBlocked?.Invoke(mouse.position.ReadValue()) == true;
            bool pointerBlocked = overInterface && (mouse == null || IsCameraPointer?.Invoke(mouse.position.ReadValue()) != true);
            bool keys = IsKeyboardBlocked?.Invoke() != true;
            // A drag that started over the world keeps going over the
            // interface and outside the window until its button comes up.
            bool gestureHeld = middleGesture && mouse != null && mouse.middleButton.isPressed;
            if (pointerBlocked && !gestureHeld)
            {
                ResetMiddleGesture();
            }

            if (keyboard == null || (pointerBlocked && !keys && !gestureHeld))
            {
                return;
            }

            // As in the original, Home eases to the player's start and keeps
            // the height; Ctrl+Home jumps there at the highest view.
            if (keys && Process.Hotkeys.Pressed("camera:base"))
            {
                ResetMiddleGesture();
                CenterOnWorldPoint(Home?.Invoke() ?? homePoint, int.MaxValue, int.MaxValue, smooth: true);
                return;
            }

            if (keys && Process.Hotkeys.Pressed("camera:baseoverview"))
            {
                ResetMiddleGesture();
                Vector3 view = transform.forward;
                if (view.y < -0.001f)
                {
                    Vector3 home = Home?.Invoke() ?? homePoint;
                    Snap(home - view * ((OriginalHeight - home.y) / -view.y), transform.rotation);
                }

                return;
            }

            if (keys && Process.Hotkeys.Pressed("camera:reset"))
            {
                ResetDefaultView(smooth: true);
                return;
            }

            bool pointerLive = !pointerBlocked || gestureHeld;
            bool middleButtonPressed = pointerLive && mouse!.middleButton.isPressed;
            Vector2 mousePosition = mouse != null ? mouse.position.ReadValue() : Vector2.zero;
            if (!pointerBlocked && mouse!.middleButton.wasPressedThisFrame)
            {
                middlePressPosition = mousePosition;
                middleGesture = true;
                middleDragging = false;
                middleOrbitGesture = keyboard.altKey.isPressed;
            }
            else if (!middleButtonPressed)
            {
                ResetMiddleGesture();
            }
            // A gesture cut short (Home, a modal) stays over until the
            // button is pressed again, rather than turning into a pan.
            else if (middleGesture && !middleDragging &&
                     (mousePosition - middlePressPosition).sqrMagnitude >=
                     MiddleDragThreshold * MiddleDragThreshold)
            {
                // A pan moves with the pointer, and the free camera's grabs
                // the ground under the press; a turn swings around the ground
                // the view looks at.
                // The free camera turns in place: at the horizon or the sky no
                // ground lies at the centre of its view.
                middleAnchorPoint = transform.position;
                middleDragPosition = middlePressPosition;
                middleDragging = Unrestricted == middleOrbitGesture || TryGetWorldPoint(
                    middleOrbitGesture ? TargetCamera.pixelRect.center : middlePressPosition,
                    out middleAnchorPoint);
                orbitDistance = Vector3.Distance(
                    transform.position,
                    middleAnchorPoint);
            }

            Vector2 mouseDelta = pointerLive ? mouse!.delta.ReadValue() : Vector2.zero;
            if (!pointerLive || consumeMouseWheel)
            {
                gestures = default;
            }

            // Players turn a Shift-wheel into horizontal scrolling; Shift is
            // held while planning buildings, and the wheel still zooms.
            Vector2 wheel = gestures.Wheel;
            float scroll = keyboard.shiftKey.isPressed && Mathf.Abs(wheel.x) > Mathf.Abs(wheel.y) ? wheel.x : wheel.y;
            Vector2 movement = Vector2.zero;
            if (keys && Process.Hotkeys.Held("camera:panup", keyboard))
            {
                movement.y += 1f;
            }

            if (keys && Process.Hotkeys.Held("camera:pandown", keyboard))
            {
                movement.y -= 1f;
            }

            if (keys && Process.Hotkeys.Held("camera:panright", keyboard))
            {
                movement.x += 1f;
            }

            if (keys && Process.Hotkeys.Held("camera:panleft", keyboard))
            {
                movement.x -= 1f;
            }

            float vertical = 0f;
            if (keys && Process.Hotkeys.Held("camera:raise", keyboard))
            {
                vertical += 1f;
            }

            if (keys && Process.Hotkeys.Held("camera:lower", keyboard))
            {
                vertical -= 1f;
            }

            float turn = 0f;
            if (keys && Process.Hotkeys.Held("camera:rotateright", keyboard))
            {
                turn += 1f;
            }

            if (keys && Process.Hotkeys.Held("camera:rotateleft", keyboard))
            {
                turn -= 1f;
            }

            float turnDegrees = turn * keyRotationSpeed * Settings.Current.CameraRotationSpeed * deltaTime;
            if (middleDragging)
            {
                UpdateDrag(mousePosition, mouseDelta, scroll, movement, vertical, turnDegrees, deltaTime, keyboard);
                Snap(transform.position, transform.rotation);
                return;
            }

            // A press short of a drag leaves the keys working; the wheel and
            // edge scrolling wait for the button.
            if (middleButtonPressed)
            {
                scroll = 0f;
            }
            else
            {
                ApplyGestures(mousePosition, gestures);
            }

            // The bands sit above the interface, as in the original: HUD art
            // at the screen edge does not stop them, menus, chat and a drag on
            // the interface (the minimap, a window's header) and an open
            // editor menu do. A visible top bar narrows the top band so
            // pointing at its strip does not pan the camera.
            if (mouse != null && keys && Interface?.Pointer.IsDragging != true && Interface?.Pointer.IsBlocked != true &&
                Interface?.IsAnyModalOpen != true && Interface?.IsMenuInputBlocked != true &&
                !middleButtonPressed &&
                Settings.Current.EdgeScrolling && !EdgeScrollingPaused &&
                !keyboard.ctrlKey.isPressed && !keyboard.altKey.isPressed && !Process.Hotkeys.FiredThisFrame)
            {
                EdgeScroll = EdgeAt(C3WindowFrame.EdgeScrollPosition(mousePosition), new Vector2(Screen.width, Screen.height),
                    Interface?.IsTopBarVisible == true, overInterface);
            }

            // Arrow keys set the speed of both, as in the original.
            bool byKeys = movement != Vector2.zero;
            movement += EdgeScroll;
            if (movement.sqrMagnitude > 1f)
            {
                movement.Normalize();
            }

            // The wheel moves the view at once, also while it glides; the
            // free camera's eases, by steps that grow with its height.
            float zoomSteps = 0f;
            if (Unrestricted) zoomSteps = Mathf.Abs(scroll) > 0.01f ? Mathf.Sign(scroll) : 0f;
            else if (scroll != 0f) Shift(WheelShift(targetPosition, targetRotation, Notches(scroll)));
            if (keys && Process.Hotkeys.Held("camera:zoomin", keyboard))
            {
                zoomSteps += KeyZoomStepsPerSecond * deltaTime;
            }

            if (keys && Process.Hotkeys.Held("camera:zoomout", keyboard))
            {
                zoomSteps -= KeyZoomStepsPerSecond * deltaTime;
            }

            if (smoothElapsed < smoothDuration &&
                (movement != Vector2.zero || vertical != 0f || turnDegrees != 0f || zoomSteps != 0f))
            {
                Snap(transform.position, transform.rotation);
            }

            Vector3 targetForward = targetRotation * Vector3.forward;
            GroundAxes(targetRotation, out Vector3 forward, out Vector3 right);
            if (Unrestricted)
            {
                targetPosition += (right * movement.x + forward * movement.y) * (KeySpeed(targetPosition.y, keyboard) * deltaTime);
            }
            else if (movement != Vector2.zero)
            {
                scrollVelocity = (right * movement.x + forward * movement.y) *
                    ScrollSpeed(targetPosition.y, byKeys, byKeys && keyboard.shiftKey.isPressed);
                Shift(scrollVelocity * deltaTime);
                coastLeft = CoastSeconds;
            }
            else if (coast > 0f && smoothElapsed >= smoothDuration)
            {
                Shift(scrollVelocity * Mathf.Min(coast, deltaTime));
                coastLeft = coast - deltaTime;
            }

            Vector3 position = targetPosition;
            float heightScale = HeightScale(position.y);
            float speed = KeySpeed(position.y, keyboard);

            if (zoomSteps != 0f && targetForward.y < -0.001f)
            {
                float zoomDistance =
                    zoomSteps * zoomSpeed * Settings.Current.CameraZoomSpeed * heightScale;
                float zoomHeight =
                    position.y + targetForward.y * zoomDistance;
                if (zoomHeight < LowestHeight)
                {
                    zoomDistance =
                        (LowestHeight - position.y) / targetForward.y;
                }
                else if (zoomHeight > HighestHeight)
                {
                    zoomDistance =
                        (HighestHeight - position.y) / targetForward.y;
                }

                position += targetForward * zoomDistance;
            }

            position.y += vertical * speed * deltaTime;
            position.y = Mathf.Clamp(position.y, LowestHeight, HighestHeight);

            if (turnDegrees != 0f)
            {
                // Turns about the ground point at the centre of the view.
                Quaternion yawTurn = Quaternion.AngleAxis(turnDegrees, Vector3.up);
                Plane plane = new(Vector3.up, Vector3.up * orbitPlaneHeight);
                Ray ray = new(position, targetForward);
                Vector3 pivot = plane.Raycast(ray, out float distance) ? ray.GetPoint(distance) : position;
                position = pivot + yawTurn * (position - pivot);
                targetRotation = yawTurn * targetRotation;
            }

            targetPosition = position;
        }

        // Touch surface gestures follow the fingers at once, without easing:
        // the map under the pointer moves with them, and a pinch and a turn
        // keep it under the pointer. A swipe begun with Alt orbits like an
        // Alt+middle drag. The easing of keys and the wheel carries on beside
        // them.
        private void ApplyGestures(Vector2 pointer, C3PointerGestures gestures)
        {
            // The editor reports pinch and rotate over its other windows too.
            if (!TargetCamera.pixelRect.Contains(pointer))
            {
                return;
            }

            if (smoothElapsed < smoothDuration &&
                (gestures.Pan != Vector2.zero || gestures.Orbit != Vector2.zero ||
                 gestures.Pinch != 0f || gestures.Rotation != 0f))
            {
                Snap(transform.position, transform.rotation);
            }

            if (gestures.Orbit != Vector2.zero)
            {
                Snap(transform.position, transform.rotation);
                // The free camera turns in place, as its Alt+middle drag does:
                // at the horizon or the sky no ground lies at the centre of its view.
                middleAnchorPoint = transform.position;
                if (Unrestricted || TryGetWorldPoint(TargetCamera.pixelRect.center, out middleAnchorPoint))
                {
                    orbitDistance = Vector3.Distance(transform.position, middleAnchorPoint);
                    UpdateOrbit(gestures.Orbit, 0f, 0f, TouchpadOrbitSensitivity);
                    Snap(transform.position, transform.rotation);
                }
            }

            if (gestures.Pan != Vector2.zero && TryGetWorldPoint(pointer, out Vector3 grabbed))
            {
                Plane plane = new(Vector3.up, grabbed);
                Ray from = TargetCamera.ScreenPointToRay(new Vector3(pointer.x, pointer.y, 0f));
                Vector2 moved = pointer + gestures.Pan;
                Ray to = TargetCamera.ScreenPointToRay(new Vector3(moved.x, moved.y, 0f));
                if (plane.Raycast(from, out float fromDistance) && plane.Raycast(to, out float toDistance))
                {
                    Vector3 shift = from.GetPoint(fromDistance) - to.GetPoint(toDistance);
                    shift.y = 0f;
                    Shift(shift);
                }
            }

            if (gestures.Pinch != 0f && TryGetWorldPoint(pointer, out Vector3 focus))
            {
                Vector3 position = transform.position;
                float above = position.y - focus.y;
                if (above > 0.001f)
                {
                    float scale = Mathf.Pow(Mathf.Max(1f + gestures.Pinch, 0.01f), -Settings.Current.CameraZoomSpeed);
                    scale = Mathf.Clamp(scale, (LowestHeight - focus.y) / above, (HighestHeight - focus.y) / above);
                    Shift(focus + (position - focus) * scale - position);
                }
            }

            if (gestures.Rotation != 0f && TryGetWorldPoint(pointer, out Vector3 pivot))
            {
                float before = HomeHeadingOffset();
                Quaternion turn = Quaternion.AngleAxis(gestures.Rotation, Vector3.up);
                transform.SetPositionAndRotation(
                    pivot + turn * (transform.position - pivot),
                    turn * transform.rotation);
                TurnTarget(pivot, gestures.Rotation);
                SyncAngles();
                float after = HomeHeadingOffset();
                // A detent at the default heading, felt as the turn passes it.
                if (Mathf.Abs(before) < 90f && Mathf.Sign(before) != Mathf.Sign(after))
                {
                    process?.Trackpad.Haptic(C3TrackpadHaptic.Alignment);
                }
            }

            if (gestures.RotationEnded)
            {
                float offset = HomeHeadingOffset();
                if (Mathf.Abs(offset) > 0.01f && Mathf.Abs(offset) < HomeHeadingSnap &&
                    TryGetWorldPoint(pointer, out Vector3 snapPivot))
                {
                    TurnTarget(snapPivot, -offset);
                    if (Mathf.Abs(offset) > 0.5f)
                    {
                        process?.Trackpad.Haptic(C3TrackpadHaptic.Alignment);
                    }
                }
            }

            if (gestures.SmartZoom)
            {
                SmartZoom(pointer);
            }
        }

        private void TurnTarget(Vector3 pivot, float degrees)
        {
            Quaternion turn = Quaternion.AngleAxis(degrees, Vector3.up);
            targetPosition = pivot + turn * (targetPosition - pivot);
            targetRotation = turn * targetRotation;
        }

        // Degrees from the default view's heading, or from north before the
        // map captured one.
        private float HomeHeadingOffset()
        {
            float home = defaultFocalLength > 0f ? defaultViewRotation.eulerAngles.y : 0f;
            return Mathf.DeltaAngle(home, targetRotation.eulerAngles.y);
        }

        // A two-finger double tap brings back the default view centred on the
        // ground under the pointer; another tap there toggles to the overview,
        // from the original's highest view, and back.
        private void SmartZoom(Vector2 pointer)
        {
            if (defaultFocalLength <= 0f || defaultViewOffset.y <= 0.001f ||
                !TryGetWorldPoint(pointer, out Vector3 point))
            {
                return;
            }

            bool untouched = targetPosition == smartZoomTarget && targetRotation == defaultViewRotation;
            smartZoomOverview = untouched && !smartZoomOverview;
            Vector3 offset = defaultViewOffset;
            if (smartZoomOverview)
            {
                offset *= Mathf.Max((OriginalHeight - point.y) / defaultViewOffset.y, 1f);
            }

            TargetCamera.orthographic = false;
            SetFocalProjection(defaultFocalLength, defaultDepthOfView);
            ResetMiddleGesture();
            smartZoomTarget = point + offset;
            SmoothMove(smartZoomTarget, defaultViewRotation);
        }

        private void Shift(Vector3 shift)
        {
            transform.position += shift;
            targetPosition += shift;
            smoothStartPosition += shift;
        }

        // Unity reports a wheel's notch as 1 and a finer wheel's share of one
        // as a fraction; a script's pointer turns it by Windows' 120.
        internal static float Notches(float scroll) =>
            Mathf.Abs(scroll) < WindowsNotch / 4f ? scroll : scroll / WindowsNotch;

        // The wheel's step along the view, which keeps the ground at its
        // centre; notches: up is positive and comes closer.
        private Vector3 WheelShift(Vector3 position, Quaternion rotation, float notches)
        {
            Vector3 view = rotation * Vector3.forward;
            if (view.y >= -0.001f) return Vector3.zero;
            bool high = position.y > OriginalHeight + 0.01f || (notches < 0f && position.y > OriginalHeight - 0.01f);
            float step = high ? HighWheelHeightStep : WheelHeightStep;
            float height = Mathf.Clamp(position.y - notches * step * Settings.Current.CameraZoomSpeed,
                LowestHeight, HighestHeight);
            return view * ((height - position.y) / view.y);
        }

        // Which way a pointer at this point of the screen scrolls. The
        // corner squares reach past the bands only over the world, so they
        // take nothing from the minimap; a visible top bar leaves the top a
        // narrow band and no corners.
        internal static Vector2Int EdgeAt(Vector2 point, Vector2 screen, bool topBar, bool overInterface)
        {
            // Corners can report the exact screen size.
            if (point.x < 0f || point.x > screen.x || point.y < 0f || point.y > screen.y) return Vector2Int.zero;
            var edge = new Vector2Int(Side(point.x, screen.x, EdgeBand, EdgeBand),
                Side(point.y, screen.y, EdgeBand, topBar ? TopBarEdgePanSize : EdgeBand));
            var corner = new Vector2Int(Side(point.x, screen.x, EdgeCorner, EdgeCorner),
                Side(point.y, screen.y, EdgeCorner, topBar ? TopBarEdgePanSize : EdgeCorner));
            return corner.x != 0 && corner.y != 0 && (edge != Vector2Int.zero || !overInterface) ? corner : edge;

            static int Side(float at, float size, float low, float high) => at <= low ? -1 : at >= size - high ? 1 : 0;
        }

        // Held camera keys add to a middle drag, and so does the wheel.
        // Rotate keys turn about the ground under the pointer. The free
        // camera's pan keeps the ground it grabbed under the pointer.
        private void UpdateDrag(
            Vector2 mousePosition,
            Vector2 mouseDelta,
            float scroll,
            Vector2 movement,
            float vertical,
            float turnDegrees,
            float deltaTime,
            Keyboard keyboard)
        {
            if (movement.sqrMagnitude > 1f)
            {
                movement.Normalize();
            }

            Vector3 position = transform.position;
            float speed = KeySpeed(position.y, keyboard);
            GroundAxes(transform.rotation, out Vector3 forward, out Vector3 right);
            float across = Unrestricted ? speed : ScrollSpeed(position.y, byKeys: true, keyboard.shiftKey.isPressed);
            Vector3 shift = (right * movement.x + forward * movement.y) * (across * deltaTime);
            if (vertical != 0f)
            {
                shift.y = Mathf.Clamp(position.y + vertical * speed * deltaTime, LowestHeight, HighestHeight) - position.y;
            }

            transform.position = position + shift;
            middleAnchorPoint += new Vector3(shift.x, 0f, shift.z);
            if (middleOrbitGesture)
            {
                // The orbit holds the ground at the centre of the view, so a
                // new height grabs it again.
                if (shift.y != 0f &&
                    TryGetWorldPoint(TargetCamera.pixelRect.center, out Vector3 anchor))
                {
                    middleAnchorPoint = anchor;
                    orbitDistance = Vector3.Distance(transform.position, anchor);
                }

                UpdateOrbit(mouseDelta, scroll, turnDegrees, Unrestricted ? FreeLookDegreesPerPixel : LookDegreesPerPixel);
                return;
            }

            if (turnDegrees != 0f && (Unrestricted || TryGetWorldPoint(mousePosition, out middleAnchorPoint)))
            {
                Quaternion yawTurn = Quaternion.AngleAxis(turnDegrees, Vector3.up);
                transform.SetPositionAndRotation(
                    middleAnchorPoint + yawTurn * (transform.position - middleAnchorPoint),
                    yawTurn * transform.rotation);
                SyncAngles();
            }

            if (Unrestricted)
            {
                UpdatePan(mousePosition);
                return;
            }

            if (scroll != 0f) transform.position += WheelShift(transform.position, transform.rotation, Notches(scroll));
            // As in the original, the same hand movement covers the same
            // ground from every height.
            GroundAxes(transform.rotation, out forward, out right);
            Vector2 dragged = mousePosition - middleDragPosition;
            middleDragPosition = mousePosition;
            transform.position -= right * (dragged.x / DragPixelsAcross) + forward * (dragged.y / DragPixelsAlong);
        }

        // Photo mode's arrow keys (C3PhotoMode): heading and pitch in place,
        // pitch within the free camera's limits.
        public void Turn(float yaw, float pitchTurn, float deltaTime)
        {
            if (process == null || yaw == 0f && pitchTurn == 0f) return;
            if (smoothElapsed < smoothDuration) Snap(transform.position, transform.rotation);
            float degrees = PhotoTurnSpeed * Settings.Current.CameraRotationSpeed * deltaTime;
            Vector3 angles = targetRotation.eulerAngles;
            float lookDown = Mathf.Clamp(NormalizeAngle(angles.x) + pitchTurn * degrees, -89f, 89f);
            targetRotation = Quaternion.Euler(lookDown, angles.y + yaw * degrees, 0f);
        }

        // Photo mode's keys (C3PhotoMode): across the ground as the view
        // faces and straight up or down, at the camera keys' speed; the
        // camera eases there as it does for them.
        public void Fly(Vector2 movement, float vertical, float deltaTime)
        {
            if (Keyboard.current is not { } keyboard || process == null || movement == Vector2.zero && vertical == 0f) return;
            if (smoothElapsed < smoothDuration) Snap(transform.position, transform.rotation);
            GroundAxes(targetRotation, out Vector3 forward, out Vector3 right);
            float speed = KeySpeed(targetPosition.y, keyboard);
            Vector3 position = targetPosition + (right * movement.x + forward * movement.y + Vector3.up * vertical) * (speed * deltaTime);
            position.y = Mathf.Clamp(position.y, LowestHeight, HighestHeight);
            targetPosition = position;
        }

        // The focal length the map's view starts with, or 0 before one is set.
        public float DefaultFocalLength => defaultFocalLength;

        private float KeySpeed(float height, Keyboard keyboard)
        {
            float speed = moveSpeed * Settings.Current.CameraMoveSpeed * HeightScale(height);
            return keyboard.shiftKey.isPressed ? speed * fastMultiplier : speed;
        }

        // Across the ground, in units a second. fast: Shift with a camera
        // key, which the original lacks.
        private float ScrollSpeed(float height, bool byKeys, bool fast) =>
            (ScrollSpeedAtGround + ScrollSpeedPerHeight * height) * (byKeys ? KeyScrollFactor : EdgeScrollFactor) *
            Settings.Current.CameraMoveSpeed * (fast ? fastMultiplier : 1f);

        private static float HeightScale(float height) => Mathf.Max(height / 80f, 0.25f);

        private static void GroundAxes(Quaternion rotation, out Vector3 forward, out Vector3 right)
        {
            forward = Vector3.ProjectOnPlane(rotation * Vector3.forward, Vector3.up);
            if (forward.sqrMagnitude < 0.0001f)
            {
                forward = Vector3.forward;
            }
            else
            {
                forward.Normalize();
            }

            right = Vector3.Cross(Vector3.up, forward).normalized;
        }

        private void UpdatePan(Vector2 mousePosition)
        {
            Camera camera = TargetCamera;
            Ray ray = camera.ScreenPointToRay(
                new Vector3(mousePosition.x, mousePosition.y, 0f));
            Plane plane = new(Vector3.up, middleAnchorPoint);
            if (!plane.Raycast(ray, out float distance))
            {
                return;
            }

            transform.position += middleAnchorPoint - ray.GetPoint(distance);
        }

        // The camera swings around the ground point at the centre of the
        // view: the point keeps its place on screen and its distance, and the
        // cursor only supplies the turn. A turn that would take the camera past its height limits
        // stops there.
        private void UpdateOrbit(Vector2 mouseDelta, float scroll, float keyYaw, float degreesPerPixel)
        {
            Camera camera = TargetCamera;
            if (Mathf.Abs(scroll) > 0.01f)
            {
                Vector3 offset = transform.position - middleAnchorPoint;
                float heightPerDistance = offset.y / Mathf.Max(offset.magnitude, 0.001f);
                float heightScale = HeightScale(transform.position.y);
                float zoomed = orbitDistance -
                    Mathf.Sign(scroll) * zoomSpeed * Settings.Current.CameraZoomSpeed * heightScale;
                if (heightPerDistance > 0.001f)
                {
                    orbitDistance = Mathf.Clamp(
                        zoomed,
                        Mathf.Max(0.5f, (LowestHeight - middleAnchorPoint.y) / heightPerDistance),
                        (HighestHeight - middleAnchorPoint.y) / heightPerDistance);
                    transform.position = middleAnchorPoint + offset.normalized * orbitDistance;
                }
            }

            float sensitivity = degreesPerPixel * Settings.Current.CameraRotationSpeed;
            float yawDelta = mouseDelta.x * sensitivity + keyYaw;
            float minimumPitch = Unrestricted ? -89f : MinimumOrbitPitch(camera.fieldOfView);
            float pitchDelta = Mathf.Clamp(
                pitch - mouseDelta.y * sensitivity,
                minimumPitch,
                89f) - pitch;
            Vector3 startPosition = transform.position;
            Quaternion startRotation = transform.rotation;
            if (!TryOrbit(startPosition, startRotation, yawDelta, pitchDelta))
            {
                // A turn about the vertical keeps the height, so only the
                // pitch can meet a limit: take the largest share that fits.
                float fitting = 0f;
                float failing = 1f;
                for (int step = 0; step < 12; step++)
                {
                    float share = (fitting + failing) * 0.5f;
                    if (TryOrbit(startPosition, startRotation, yawDelta, pitchDelta * share))
                    {
                        fitting = share;
                    }
                    else
                    {
                        failing = share;
                    }
                }

                pitchDelta *= fitting;
                TryOrbit(startPosition, startRotation, yawDelta, pitchDelta);
            }

            pitch += pitchDelta;
            yaw += yawDelta;
        }

        // The lowest a turn tilts the view: the top of the view stays below
        // the horizon.
        internal static float MinimumOrbitPitch(float fieldOfView) => Mathf.Max(20f, fieldOfView * 0.5f + 0.1f);

        // Moves the camera, keeping its rotation and height, until the ground
        // point at the centre of its view lies within the focus bounds. That
        // point is on the terrain, at the height a jump centres on, so a view
        // of a hill at the border stays centred on it.
        internal Vector3 ClampFocus(Vector3 position, Quaternion rotation)
        {
            if (Unrestricted && Ground != null)
                position.y = Mathf.Max(position.y, Ground.Height(position.x, position.z) + FreeClearance);
            if (FocusBounds is not Rect bounds)
            {
                return position;
            }

            // The free camera's view may meet the ground beyond everything or
            // not at all (the horizon, the sky): it keeps itself over the edge world.
            if (Unrestricted)
                return new Vector3(
                    Mathf.Clamp(position.x, bounds.xMin - FreeFocusMargin, bounds.xMax + FreeFocusMargin), position.y,
                    Mathf.Clamp(position.z, bounds.yMin - FreeFocusMargin, bounds.yMax + FreeFocusMargin));

            Vector3 forward = rotation * Vector3.forward;
            Ray ray = new(position, forward);
            Vector3 focus;
            if (Ground == null || !Ground.TryIntersect(ray, beyondMap: true, out focus))
            {
                if (!new Plane(Vector3.up, Vector3.up * orbitPlaneHeight).Raycast(ray, out float distance))
                {
                    focus = position;
                }
                else
                {
                    focus = ray.GetPoint(distance);
                }
            }

            if (bounds.Contains(new Vector2(focus.x, focus.z)))
            {
                return position;
            }

            Vector3 clamped = new(
                Mathf.Clamp(focus.x, bounds.xMin, bounds.xMax),
                orbitPlaneHeight,
                Mathf.Clamp(focus.z, bounds.yMin, bounds.yMax));
            if (Ground != null)
            {
                clamped.y = Ground.Height(clamped.x, clamped.z);
            }

            if (forward.y > -0.001f || position.y <= clamped.y)
            {
                return position + new Vector3(clamped.x - focus.x, 0f, clamped.z - focus.z);
            }

            return clamped - forward * ((position.y - clamped.y) / -forward.y);
        }

        private bool TryOrbit(
            Vector3 startPosition,
            Quaternion startRotation,
            float yawDelta,
            float pitchDelta)
        {
            Quaternion yawRotation = Quaternion.AngleAxis(yawDelta, Vector3.up);
            Quaternion turn = Quaternion.AngleAxis(
                pitchDelta,
                yawRotation * (startRotation * Vector3.right)) * yawRotation;
            Vector3 position = middleAnchorPoint + turn * (startPosition - middleAnchorPoint);
            if (position.y < LowestHeight - 0.001f ||
                position.y > HighestHeight + 0.001f)
            {
                transform.SetPositionAndRotation(startPosition, startRotation);
                return false;
            }

            transform.SetPositionAndRotation(position, turn * startRotation);
            return true;
        }

        private bool TryGetWorldPoint(
            Vector2 screenPosition,
            out Vector3 worldPoint)
        {
            if (Ground != null &&
                Ground.TryProject(TargetCamera, screenPosition, out worldPoint))
            {
                return true;
            }

            Ray ray = TargetCamera.ScreenPointToRay(
                new Vector3(screenPosition.x, screenPosition.y, 0f));
            Plane plane = new(Vector3.up, Vector3.up * orbitPlaneHeight);
            if (plane.Raycast(ray, out float distance))
            {
                worldPoint = ray.GetPoint(distance);
                return true;
            }

            worldPoint = default;
            return false;
        }

        private void ResetMiddleGesture()
        {
            middleGesture = false;
            middleDragging = false;
            middleOrbitGesture = false;
        }

        private static float NormalizeAngle(float angle)
        {
            return angle > 180f ? angle - 360f : angle;
        }

        private void ApplyFocalProjection()
        {
            if (!focalProjectionEnabled)
            {
                return;
            }

            ApplyFocalProjection(
                TargetCamera,
                projectionFocalLength,
                projectionDepthOfView,
                ProjectionHeight);
        }
    }
}
