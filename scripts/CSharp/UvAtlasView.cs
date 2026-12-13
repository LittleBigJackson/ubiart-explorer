using Godot;
using System;
using System.Collections.Generic;

// Draws a texture fitted to the panel (whole image visible) with the UV
// patch outlines on top. Mouse wheel = zoom at cursor, drag = pan,
// double click = fit again.
public sealed partial class UvAtlasView : Control
{
	public sealed class Outline
	{
		// Closed polyline in normalized UV space (0..1). Includes the Bezier
		// edges, so it matches what the mesh actually samples.
		public Vector2[] Curve = Array.Empty<Vector2>();

		// The plain 4-corner quad (0,2,3,1), for comparing with the curve.
		public Vector2[] Quad = Array.Empty<Vector2>();

		public Color Color = Colors.White;

		// Bank / template that owns the patch (used for highlighting).
		public uint OwnerBankId;
		public int OwnerTemplate;
	}

	public bool ShowOutlines { get; set; } = true;
	public bool ShowStraightQuads { get; set; } = false;

	private Texture2D? _texture;
	private string? _texturePath;

	private List<Outline> _outlines = new();
	private string? _outlinesTexturePath;

	private uint _highlightBank;
	private int _highlightTemplate = -1;

	private float _zoom = 1.0f;
	private Vector2 _offset = Vector2.Zero;
	private bool _userView = false;
	private bool _dragging = false;

	private const float Margin = 6.0f;
	private const float MaxZoom = 32.0f;

	public UvAtlasView()
	{
		ClipContents = true;
		MouseFilter = MouseFilterEnum.Stop;
		CustomMinimumSize = new Vector2(0, 120);
		SizeFlagsHorizontal = SizeFlags.ExpandFill;
		SizeFlagsVertical = SizeFlags.ExpandFill;
	}

	public void SetTexture(Texture2D? texture, string? path)
	{
		_texture = texture;
		_texturePath = path;
		_userView = false;
		FitToView();
	}

	public void ClearAll()
	{
		_texture = null;
		_texturePath = null;
		_outlines = new List<Outline>();
		_outlinesTexturePath = null;
		_highlightTemplate = -1;
		QueueRedraw();
	}

	// The outlines belong to one atlas; they are only drawn while that atlas
	// is the displayed texture.
	public void SetOutlines(List<Outline> outlines, string texturePath)
	{
		_outlines = outlines;
		_outlinesTexturePath = texturePath;
		QueueRedraw();
	}

	public void SetHighlight(uint bankId, int templateIndex)
	{
		_highlightBank = bankId;
		_highlightTemplate = templateIndex;
		QueueRedraw();
	}

	public void FitToView()
	{
		_userView = false;

		if (_texture == null || Size.X <= 1 || Size.Y <= 1)
		{
			QueueRedraw();
			return;
		}

		Vector2 ts = _texture.GetSize();
		Vector2 avail = Size - new Vector2(Margin * 2, Margin * 2);

		_zoom = Mathf.Max(0.01f, Mathf.Min(avail.X / ts.X, avail.Y / ts.Y));
		_offset = (Size - ts * _zoom) * 0.5f;

		QueueRedraw();
	}

	public override void _Notification(int what)
	{
		if (what == NotificationResized && !_userView)
			FitToView();
	}

	public override void _GuiInput(InputEvent @event)
	{
		if (_texture == null)
			return;

		if (@event is InputEventMouseButton button)
		{
			if (button.ButtonIndex == MouseButton.WheelUp && button.Pressed)
			{
				ZoomAt(button.Position, 1.15f);
				AcceptEvent();
			}
			else if (button.ButtonIndex == MouseButton.WheelDown && button.Pressed)
			{
				ZoomAt(button.Position, 1.0f / 1.15f);
				AcceptEvent();
			}
			else if (button.ButtonIndex == MouseButton.Left ||
				button.ButtonIndex == MouseButton.Middle)
			{
				if (button.Pressed && button.DoubleClick)
					FitToView();
				else
					_dragging = button.Pressed;

				AcceptEvent();
			}
		}
		else if (@event is InputEventMouseMotion motion && _dragging)
		{
			_offset += motion.Relative;
			_userView = true;
			QueueRedraw();
			AcceptEvent();
		}
	}

	private void ZoomAt(Vector2 screenPoint, float factor)
	{
		float newZoom = Mathf.Clamp(_zoom * factor, 0.05f, MaxZoom);
		float applied = newZoom / _zoom;

		_offset = screenPoint - (screenPoint - _offset) * applied;
		_zoom = newZoom;
		_userView = true;

		// Pixel-exact when zoomed in, smooth when zoomed out.
		TextureFilter = _zoom >= 3.0f
			? TextureFilterEnum.Nearest
			: TextureFilterEnum.Linear;

		QueueRedraw();
	}

	public override void _Draw()
	{
		DrawRect(new Rect2(Vector2.Zero, Size), new Color(0.11f, 0.11f, 0.11f));

		if (_texture == null)
			return;

		Vector2 ts = _texture.GetSize();
		Rect2 imageRect = new Rect2(_offset, ts * _zoom);

		// Backdrop so transparent areas read as "empty atlas".
		DrawRect(imageRect, new Color(0.19f, 0.19f, 0.19f));
		DrawTextureRect(_texture, imageRect, false);
		DrawRect(imageRect, new Color(1, 1, 1, 0.3f), false, 1.0f);

		bool overlayMatches = _outlinesTexturePath != null &&
			_texturePath != null &&
			string.Equals(
				_outlinesTexturePath,
				_texturePath,
				StringComparison.OrdinalIgnoreCase);

		if (!ShowOutlines || !overlayMatches)
			return;

		bool anyHighlight = _highlightTemplate >= 0;

		foreach (Outline outline in _outlines)
		{
			bool highlighted = anyHighlight &&
				outline.OwnerBankId == _highlightBank &&
				outline.OwnerTemplate == _highlightTemplate;

			Color color = outline.Color;
			float width = 2.0f;

			if (anyHighlight)
			{
				color.A = highlighted ? 1.0f : 0.35f;
				width = highlighted ? 3.0f : 1.5f;
			}

			if (ShowStraightQuads && outline.Quad.Length >= 3)
			{
				DrawPolyline(
					Project(outline.Quad, ts, true),
					new Color(1, 1, 1, anyHighlight && !highlighted ? 0.2f : 0.55f),
					1.0f
				);
			}

			if (outline.Curve.Length >= 3)
			{
				DrawPolyline(
					Project(outline.Curve, ts, true),
					color,
					width,
					true
				);
			}

			if (highlighted && outline.Quad.Length == 4)
			{
				foreach (Vector2 corner in outline.Quad)
				{
					Vector2 p = corner * ts * _zoom + _offset;
					DrawCircle(p, 3.0f, Colors.White);
				}
			}
		}
	}

	// UV (0..1) -> screen, optionally closing the loop.
	private Vector2[] Project(Vector2[] uv, Vector2 textureSize, bool close)
	{
		int count = uv.Length + (close ? 1 : 0);
		Vector2[] result = new Vector2[count];

		for (int i = 0; i < uv.Length; i++)
			result[i] = uv[i] * textureSize * _zoom + _offset;

		if (close)
			result[count - 1] = result[0];

		return result;
	}
}
