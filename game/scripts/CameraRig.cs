using Godot;

namespace SprawlWerk;

/// <summary>
/// The 3D view's camera: an orthographic isometric view. A pivot on the ground
/// pans; the camera looks down at it from a fixed pitch (<see cref="Pitch"/>,
/// about 30 degrees) along one of four diagonal headings (yaw 45 + 90k degrees).
/// Zoom is a scale: 1 shows tiles about as large as the design's mock-ups,
/// <see cref="MaxZoom"/> is close in. Zooming out stops at <see cref="MinZoom"/>
/// or once the whole map fills about three quarters of the view, whichever
/// comes first (<see cref="ZoomFloor"/>), so a small map never shrinks to a speck.
///
/// Input (only while <see cref="Enabled"/>): WASD or the arrow keys pan relative
/// to the view, right- or middle-drag drags the ground (left-drag too while
/// <see cref="LeftDragPans"/> says so: the query tool), the wheel zooms toward
/// the cursor, + and - zoom at the middle of the view, comma and period turn the
/// view a quarter turn (Q is the query tool). On a trackpad, pinch zooms at the
/// fingers, a two-finger swipe drags the ground, and an Option-swipe sideways
/// turns the view. A turn eases over a fraction of a
/// second; picking stays exact throughout because it always casts through the
/// camera as it is drawn this frame.
///
/// Developer flags, for captures: <c>--camera-zoom=Z</c> and <c>--camera-turns=N</c>
/// set the starting zoom and quarter turns.
/// </summary>
public partial class CameraRig : Node3D
{
    public const float MinZoom = 0.35f;
    public const float MaxZoom = 2.4f;
    public const float DefaultZoom = 1.6f;
    public const float Pitch = 30f;
    private const float BaseYaw = 45f;
    private const float ViewHeightAtZoom1 = 24f; // world units across the screen's height at zoom 1
    private const float KeyPanSpeed = 0.9f;      // screen heights per second
    private const float TurnSeconds = 0.28f;
    private const float ZoomStep = 1.15f;
    private const float SwipePixels = 2f;    // screen pixels per unit of trackpad swipe
    private const float SwipePerTurn = 12f;  // sideways Option-swipe that makes a quarter turn

    private float _swipeTurn;    // Option-swipe accumulated toward the next quarter turn

    private Camera3D _camera = null!;
    private Vector3 _pivot;
    private int _turns;          // quarter turns from the default heading
    private float _yaw = BaseYaw; // as drawn; eases toward the target heading
    private float _zoom = DefaultZoom;
    private Vector2 _mapSize = new(32, 32);
    private float? _startZoom;
    private int _startTurns;

    /// <summary>False while a menu is up or the 2D debug view is shown.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Set by the owner: true when the mouse is over the HUD, so the wheel is left alone.</summary>
    public System.Func<bool>? PointerOverUi { get; set; }

    /// <summary>Set by the owner: true when a left-drag should pan the view (the query tool builds nothing).</summary>
    public System.Func<bool>? LeftDragPans { get; set; }

    public Camera3D Camera => _camera;

    /// <summary>The view's heading in quarter turns (0..3).</summary>
    public int Turns => ((_turns % 4) + 4) % 4;

    public float Zoom => _zoom;

    public override void _Ready()
    {
        _camera = new Camera3D
        {
            Projection = Camera3D.ProjectionType.Orthogonal,
            Near = 0.5f,
        };
        AddChild(_camera);
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--camera-zoom=") && float.TryParse(arg[14..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z))
                _startZoom = Mathf.Clamp(z, MinZoom, MaxZoom);
            if (arg.StartsWith("--camera-turns=") && int.TryParse(arg[15..], out int t)) _startTurns = t;
        }
        Place();
    }

    /// <summary>Look at <paramref name="focus"/> on a map of this many tiles, at the default zoom and heading.</summary>
    public void Frame(int width, int height, Vector2 focus)
    {
        _mapSize = new Vector2(width, height);
        _pivot = new Vector3(focus.X, 0, focus.Y);
        SetView(_startZoom ?? DefaultZoom, _startTurns);
    }

    /// <summary>Jump straight to a zoom and heading (no easing); for start-up and tests.</summary>
    public void SetView(float zoom, int turns)
    {
        _zoom = Mathf.Clamp(zoom, ZoomFloor, MaxZoom);
        _turns = turns;
        _yaw = TargetYaw;
        Place();
    }

    /// <summary>Where the ray through a screen point meets the ground (y = 0), if it does.</summary>
    public Vector3? GroundAt(Vector2 screen)
    {
        var origin = _camera.ProjectRayOrigin(screen);
        var dir = _camera.ProjectRayNormal(screen);
        if (dir.Y > -1e-4f) return null;
        float t = -origin.Y / dir.Y;
        return origin + dir * t;
    }

    private float TargetYaw => BaseYaw + _turns * 90f;

    /// <summary>The furthest zoom out for this map: <see cref="MinZoom"/>, or where the map's diamond fills about 3/4 of the view's height.</summary>
    public float ZoomFloor
    {
        get
        {
            float mapTall = (_mapSize.X + _mapSize.Y) / Mathf.Sqrt2 * Mathf.Sin(Mathf.DegToRad(Pitch));
            return Mathf.Clamp(ViewHeightAtZoom1 * 0.75f / mapTall, MinZoom, MaxZoom);
        }
    }

    private float ViewHeight => ViewHeightAtZoom1 / _zoom;

    // How far back the camera sits. Only clipping and shadows care: far enough
    // that the nearest ground in view is in front of it, no further.
    private float Boom => 12f + ViewHeight * 1.2f;

    /// <summary>The distance from the camera that covers everything in view, for the sun's shadow range.</summary>
    public float ViewDepth => Boom + ViewHeight * 1.2f;

    public override void _Process(double delta)
    {
        float dt = (float)delta;

        // Ease a turn in progress, keeping the ground under the middle of the view still.
        if (!Mathf.IsEqualApprox(_yaw, TargetYaw))
        {
            float step = 90f / TurnSeconds * dt;
            float diff = TargetYaw - _yaw;
            _yaw = Mathf.Abs(diff) <= step ? TargetYaw : _yaw + Mathf.Sign(diff) * step;
            Place();
        }

        if (!Enabled) return;
        var move = Vector2.Zero;
        if (Input.IsKeyPressed(Key.A) || Input.IsKeyPressed(Key.Left)) move.X -= 1;
        if (Input.IsKeyPressed(Key.D) || Input.IsKeyPressed(Key.Right)) move.X += 1;
        if (Input.IsKeyPressed(Key.W) || Input.IsKeyPressed(Key.Up)) move.Y -= 1;
        if (Input.IsKeyPressed(Key.S) || Input.IsKeyPressed(Key.Down)) move.Y += 1;
        if (move != Vector2.Zero) Pan(move.Normalized() * ViewHeight * KeyPanSpeed * dt);
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (!Enabled) return;
        switch (@event)
        {
            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelUp } mb when !(PointerOverUi?.Invoke() ?? false):
                ZoomAt(mb.Position, ZoomStep);
                break;

            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelDown } mb when !(PointerOverUi?.Invoke() ?? false):
                ZoomAt(mb.Position, 1f / ZoomStep);
                break;

            case InputEventMouseMotion motion when (motion.ButtonMask & (MouseButtonMask.Right | MouseButtonMask.Middle)) != 0
                                                   || ((motion.ButtonMask & MouseButtonMask.Left) != 0 && (LeftDragPans?.Invoke() ?? false)):
                DragGround(motion.Position - motion.Relative, motion.Position);
                break;

            // Trackpad: pinch zooms at the fingers.
            case InputEventMagnifyGesture pinch when !(PointerOverUi?.Invoke() ?? false):
                ZoomAt(pinch.Position, pinch.Factor);
                break;

            // Trackpad two-finger swipe: drags the ground; with Option (Alt) held,
            // a sideways swipe turns the view a quarter turn. macOS pan gestures do not
            // carry the modifier state, so the key itself is asked as well.
            case InputEventPanGesture swipe when !(PointerOverUi?.Invoke() ?? false):
                if (swipe.AltPressed || Input.IsKeyPressed(Key.Alt))
                {
                    _swipeTurn += swipe.Delta.X;
                    if (Mathf.Abs(_swipeTurn) >= SwipePerTurn)
                    {
                        _turns += _swipeTurn > 0 ? 1 : -1;
                        _swipeTurn = 0;
                    }
                }
                else
                {
                    _swipeTurn = 0;
                    DragGround(swipe.Position, swipe.Position - swipe.Delta * SwipePixels);
                }
                break;

            case InputEventKey { Pressed: true, Keycode: Key.Equal or Key.Plus or Key.KpAdd } key when !key.MetaPressed && !key.CtrlPressed:
                ZoomAt(GetViewport().GetVisibleRect().Size / 2, ZoomStep);
                break;

            case InputEventKey { Pressed: true, Keycode: Key.Minus or Key.KpSubtract } key when !key.MetaPressed && !key.CtrlPressed:
                ZoomAt(GetViewport().GetVisibleRect().Size / 2, 1f / ZoomStep);
                break;

            case InputEventKey { Pressed: true, Echo: false, Keycode: Key.Comma }:
                _turns += 1;
                break;

            case InputEventKey { Pressed: true, Echo: false, Keycode: Key.Period }:
                _turns -= 1;
                break;
        }
    }

    // Screen-relative pan: x to the right of the view, y toward the viewer.
    private void Pan(Vector2 by)
    {
        var right = new Vector3(1, 0, 0).Rotated(Vector3.Up, Mathf.DegToRad(_yaw));
        var back = new Vector3(0, 0, 1).Rotated(Vector3.Up, Mathf.DegToRad(_yaw));
        _pivot += right * by.X + back * by.Y;
        Place();
    }

    // The ground point under the cursor follows the cursor.
    private void DragGround(Vector2 from, Vector2 to)
    {
        if (GroundAt(from) is not { } a || GroundAt(to) is not { } b) return;
        _pivot += a - b;
        Place();
    }

    // Zoom so the ground point under the cursor stays under it.
    private void ZoomAt(Vector2 screen, float factor)
    {
        var before = GroundAt(screen);
        _zoom = Mathf.Clamp(_zoom * factor, ZoomFloor, MaxZoom);
        Place();
        if (before is { } a && GroundAt(screen) is { } b)
        {
            _pivot += a - b;
            Place();
        }
    }

    private void Place()
    {
        _pivot = new Vector3(Mathf.Clamp(_pivot.X, 0, _mapSize.X), 0, Mathf.Clamp(_pivot.Z, 0, _mapSize.Y));
        if (_camera is null) return;

        _camera.Size = ViewHeight;
        _camera.Far = ViewDepth + 20f;
        float p = Mathf.DegToRad(Pitch), y = Mathf.DegToRad(_yaw);
        var offset = new Vector3(Mathf.Sin(y) * Mathf.Cos(p), Mathf.Sin(p), Mathf.Cos(y) * Mathf.Cos(p)) * Boom;
        _camera.Position = _pivot + offset;
        _camera.LookAt(_pivot, Vector3.Up);
    }
}
