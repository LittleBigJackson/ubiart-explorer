using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using UbiArtExplorer.Scenes;

// 3D scene viewer: lists the actors and friezes of an .isc.ckd, places them in a 3D world
// (UbiArt X/Y = Godot X/Y, UbiArt Z = depth), and resolves the files each one needs
// (skeleton, packs, animations, textures, shaders). Built entirely in code, so
// SceneExplorer.tscn only needs a Control root with this script.
//
// Camera: left drag = orbit, right/middle drag = pan, wheel = zoom, click = select.
public partial class SceneExplorer : Control
{
	// Set by Main before switching here, so Back returns to whatever scene was running.
	public static string ReturnScenePath = "";

	const string SettingsPath = "user://scene_explorer.cfg";

	// Templates that never draw anything themselves (heuristic on the template path).
	static bool IsLogicTemplate(string? tpl)
	{
		if (string.IsNullOrEmpty(tpl)) return false;
		string t = tpl.Replace('\\', '/').ToLowerInvariant();
		string[] marks =
		{
			"sound/", "/trigger", "cameramodifier", "lightresolver", "afxpostprocess", "prefetch",
			"/waypoint/", "checkpoint", "musictree", "/music_", "screendarker", "brickpoint",
			// Origins / Jungle Run level-design actors
			"leveldesignelements/", "/p_cam", "p_trigger", "p_invisible"
		};
		foreach (var m in marks) if (t.Contains(m)) return true;
		return false;
	}

	static readonly Color ActorColor = new(0.3f, 0.8f, 1f, 0.30f);
	static readonly Color SubSceneColor = new(0.9f, 0.7f, 0.2f, 0.30f);
	static readonly Color FriezeColor = new(0.4f, 0.9f, 0.4f, 0.70f);

	// What a frieze is for. Level-design and atmosphere friezes are not part of the plain picture:
	// the game draws them through light / fog buffers this viewer does not have, so by default they
	// are hidden (toggles below) instead of showing up as white or grey fills.
	enum FriezeClass { Normal, LevelDesign, Atmosphere }

	static FriezeClass ClassifyFrieze(string config)
	{
		string t = config.Replace('\\', '/').ToLowerInvariant();
		string file = t.Substring(t.LastIndexOf('/') + 1);

		// Level-design friezes only carry collision. Origins / Jungle Run name them "ld_*.fcg"
		// (ld_ground_1m_col_00m50, ld_treeplatform_*), Legends keeps them in leveldesignelements.
		if (t.Contains("leveldesignelements") || t.Contains("/ldfrieze/") || t.Contains("invisible") || t.Contains("/collision") ||
			file.StartsWith("ld_"))
			return FriezeClass.LevelDesign;

		// "atmosphericeffect" (no trailing slash): Jungle Run's folder is "atmosphericeffects".
		// Front / back light friezes only feed the light buffers in the game.
		if (t.Contains("atmosphericeffect") || t.Contains("simplecolor_fill") || t.Contains("haloscrollfill") ||
			t.Contains("firescrollfill") || t.Contains("particlesuspension") || t.Contains("godray") ||
			t.Contains("frontlight") || t.Contains("backlight") || t.Contains("lightfill"))
			return FriezeClass.Atmosphere;

		return FriezeClass.Normal;
	}

	// Light-like friezes are additive in the game (god rays, light surfaces, halos).
	static bool IsAdditiveSource(string source)
	{
		string t = source.ToLowerInvariant();
		return t.Contains("/lightsurface/") || t.Contains("godray") || t.Contains("haloscrollfill");
	}

	// One entry: an actor, a sub-scene actor or a frieze, plus its 3D node.
	sealed class Item
	{
		public FriezeClass Class;
		public bool HasModel;               // actor drawn from its skeleton / pack / animation (not a placeholder box)
		public string ModelInfo = "";
		public string Name = "";
		public string Source = "";          // template (.tpl) or frieze config (.fcg) path
		public AssetKind SourceKind;
		public bool IsSubScene, IsFrieze, Flipped;
		public SceneFrieze? Frieze;         // baked mesh data for friezes
		public MeshInstance3D? Outline;     // selection box (the texture is no longer tinted when selected)
		public Vector3 Center;              // centre of the mesh inside the node (friezes are not centred on their origin)
		public bool HiddenByMaterial;       // frieze that only feeds the backlight buffer (backlight.msh): not drawn in the main pass
		public bool IsLogic;                // sound / trigger / camera / fx-resolver actors with no sprite
		public bool NoGeometry;             // frieze with no baked mesh (collision-only or unknown layout): not drawn
		public float X, Y, Z, ScaleX = 1f, ScaleY = 1f, Angle;
		public ActorModel? Model;           // posed actor (kept so it can be animated)
		public int Rank;                    // position in the back-to-front draw order (0 = farthest)
		public readonly List<MeshInstance3D> Layers = new();   // one per texture run of a posed actor
		public int LastTick = -1;           // animation tick the mesh was last built for

		public Node3D? Node;
		public MeshInstance3D? Body;
		public StandardMaterial3D? Material;
		public Vector3 Half = new(0.5f, 0.5f, 0.1f);
		public Texture2D? Texture;
		public bool Shown = true;
	}

	SceneData? _scene;
	bool _originsScene;   // Origins / Jungle Run: actors are placeholder boxes, friezes are outline ribbons
	string _path = "";
	int _sceneVersion;
	readonly List<Item> _all = new();
	readonly List<Item> _shown = new();
	Item? _selectedItem;
	Item? _hoverItem;

	ItemList _list = null!;
	ItemList _deps = null!;
	readonly List<AssetRef> _depRefs = new();
	LineEdit _filter = null!;
	Label _info = null!;
	Label _rootLabel = null!;
	TextureRect _preview = null!;
	FileDialog _dialog = null!;
	FileDialog _rootDialog = null!;
	CheckBox _showSub = null!;
	CheckBox _showFriezes = null!;
	CheckBox _showLogic = null!;
	CheckBox _showActors = null!;
	CheckBox _showAtmos = null!;
	CheckBox _showLd = null!;
	bool _loadingActors;
	ActorLoader? _actorLoader;
	CheckBox _animate = null!;
	CheckBox _sortCentre = null!;
	OptionButton _animPicker = null!;
	bool _suppressAnimPick;
	double _animClock;
	int _animCursor;
	CheckBox _ortho = null!;
	Label _zLabel = null!;
	HSlider _zSlider = null!;

	// 3D view.
	Control _view = null!;
	SubViewportContainer _viewContainer = null!;
	SubViewport _viewport = null!;
	Node3D _itemsRoot = null!;
	Camera3D _camera = null!;
	Label _selectTag = null!;
	Label _hoverTag = null!;

	Vector3 _target = Vector3.Zero;
	float _yaw = 0.35f, _pitch = 0.25f, _dist = 40f;
	float _zScale = 1f;
	bool _orbiting, _panning, _dragMoved;
	Vector2 _pressPosition;

	// Asset resolution.
	readonly AssetIndex _index = new();
	string _assetRoot = "";
	bool _indexed;
	bool _loadingTextures;
	readonly Dictionary<string, SourceAssets> _assetCache = new(StringComparer.OrdinalIgnoreCase);
	readonly Dictionary<string, Texture2D?> _textureCache = new(StringComparer.OrdinalIgnoreCase);

	public override void _Ready()
	{
		LoadSettings();

		var root = new HSplitContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
		root.SetAnchorsPreset(LayoutPreset.FullRect);
		AddChild(root);

		var left = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) };
		root.AddChild(left);

		var bar = new HBoxContainer();
		left.AddChild(bar);
		var open = new Button { Text = "Open .isc.ckd" };
		open.Pressed += () => _dialog.PopupCentered(new Vector2I(900, 600));
		bar.AddChild(open);
		var copy = new Button { Text = "Copy info", TooltipText = "Copy the text of the info box to the clipboard" };
		copy.Pressed += () => DisplayServer.ClipboardSet(_info.Text);
		bar.AddChild(copy);
		var back = new Button { Text = "Back" };
		back.Pressed += () => { if (ReturnScenePath.Length > 0) GetTree().ChangeSceneToFile(ReturnScenePath); };
		bar.AddChild(back);

		var assetBar = new HBoxContainer();
		left.AddChild(assetBar);
		var folder = new Button { Text = "Asset folder..." };
		folder.TooltipText = "The folder that holds the cooked game files (the one containing world/, enginedata/ ...)";
		folder.Pressed += () => _rootDialog.PopupCentered(new Vector2I(900, 600));
		assetBar.AddChild(folder);
		var check = new Button { Text = "Check all assets" };
		check.TooltipText = "Resolve every template and frieze of this scene and write a report of what is missing";
		check.Pressed += CheckAssets;
		assetBar.AddChild(check);

		_rootLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Arbitrary };
		left.AddChild(_rootLabel);
		UpdateRootLabel();

		// View controls.
		var viewBar = new HBoxContainer();
		left.AddChild(viewBar);
		AddViewButton(viewBar, "Fit", "Frame the whole scene", FitView);
		AddViewButton(viewBar, "Front", "Look along the depth axis (the 2D game view)", () => SetAngles(0f, 0f));
		AddViewButton(viewBar, "Top", "Look from above to see the depth layers", () => SetAngles(0f, 1.55f));
		AddViewButton(viewBar, "Focus", "Move the camera to the selected item", FocusSelected);
		_ortho = new CheckBox { Text = "Ortho" };
		_ortho.Toggled += _ => UpdateCamera();
		viewBar.AddChild(_ortho);

		var zBar = new HBoxContainer();
		left.AddChild(zBar);
		_zLabel = new Label { Text = "Depth x1" };
		zBar.AddChild(_zLabel);
		_zSlider = new HSlider { MinValue = 1, MaxValue = 60, Step = 1, Value = 1, SizeFlagsHorizontal = SizeFlags.ExpandFill };
		_zSlider.TooltipText = "Exaggerates the Z distance between items (UbiArt Z is tiny next to X/Y).";
		_zSlider.ValueChanged += OnZScaleChanged;
		zBar.AddChild(_zSlider);

		var texBar = new HBoxContainer();
		left.AddChild(texBar);
		var loadTex = new Button { Text = "Load textures" };
		loadTex.TooltipText = "Find each template's first texture on disk and show it on the item's quad";
		loadTex.Pressed += () => LoadAllTextures(false);
		texBar.AddChild(loadTex);
		var clearTex = new Button { Text = "Clear textures" };
		clearTex.Pressed += ClearTextures;
		texBar.AddChild(clearTex);

		var toggles = new HBoxContainer();
		left.AddChild(toggles);
		_showSub = new CheckBox { Text = "Sub-scenes", ButtonPressed = true };
		_showSub.Toggled += _ => Refresh();
		toggles.AddChild(_showSub);
		_showFriezes = new CheckBox { Text = "Friezes", ButtonPressed = true };
		_showFriezes.Toggled += _ => Refresh();
		toggles.AddChild(_showFriezes);
		_showLogic = new CheckBox { Text = "Logic actors", ButtonPressed = false, TooltipText = "Sound, triggers, cameras, light/post-process helpers" };
		_showLogic.Toggled += _ => Refresh();
		toggles.AddChild(_showLogic);
		_showActors = new CheckBox { Text = "Actor boxes", ButtonPressed = false, TooltipText = "Placeholder boxes for actors that have no drawable model (posed actors always show)." };
		_showActors.Toggled += _ => Refresh();
		toggles.AddChild(_showActors);

		var toggles2 = new HBoxContainer();
		left.AddChild(toggles2);
		_showAtmos = new CheckBox { Text = "Fog / light friezes", ButtonPressed = true, TooltipText = "Fog, god rays, light surfaces, colour fills, tinted and blended with the colour / opacity stored in the scene. Not the game's light buffers, so an approximation." };
		_showAtmos.Toggled += _ => Refresh();
		toggles2.AddChild(_showAtmos);
		_showLd = new CheckBox { Text = "Level-design friezes", ButtonPressed = false, TooltipText = "Invisible grounds, collision and debug fills (ldfrieze/...). Never visible in the game." };
		_showLd.Toggled += _ => Refresh();
		toggles2.AddChild(_showLd);
		var loadActors = new Button { Text = "Load actors", TooltipText = "Pose every actor from its template (skeleton + pack + default animation, frame 0)" };
		loadActors.Pressed += () => LoadActors(true);
		toggles2.AddChild(loadActors);

		var toggles3 = new HBoxContainer();
		left.AddChild(toggles3);
		_animate = new CheckBox { Text = "Animate actors", ButtonPressed = false, TooltipText = "Plays each posed actor's animation. Only actors in view are updated, a few per frame. Switching it off returns every actor to frame 0." };
		_animate.Toggled += on => { if (!on) ResetPoses(); };
		toggles3.AddChild(_animate);
		_sortCentre = new CheckBox
		{
			Text = "Sort friezes by mesh centre",
			ButtonPressed = false,
			TooltipText = "Off (default): a frieze is layered at its own Z, so a deep ground (vertices spread over several Z units) sits behind what stands on it.\nOn: layered at the middle of its baked mesh depth, as before."
		};
		_sortCentre.Toggled += _ => AssignDrawOrder();
		toggles3.AddChild(_sortCentre);

		var animBar = new HBoxContainer();
		left.AddChild(animBar);
		animBar.AddChild(new Label { Text = "Animation" });
		_animPicker = new OptionButton
		{
			SizeFlagsHorizontal = SizeFlags.ExpandFill,
			ClipText = true,
			Disabled = true,
			TooltipText = "Animation the selected posed actor is shown in (every copy of its template changes). The first entry is the template's default."
		};
		_animPicker.ItemSelected += OnAnimationPicked;
		animBar.AddChild(_animPicker);

		_filter = new LineEdit { PlaceholderText = "Filter by name or template" };
		_filter.TextChanged += _ => Refresh();
		left.AddChild(_filter);

		_list = new ItemList { SizeFlagsVertical = SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 120) };
		_list.ItemSelected += i => { SelectShown((int)i, fromList: true); };
		_list.ItemActivated += i => { SelectShown((int)i, fromList: true); FocusSelected(); };
		left.AddChild(_list);

		left.AddChild(new Label { Text = "Files needed (check = found on disk)" });
		_deps = new ItemList { CustomMinimumSize = new Vector2(0, 110) };
		_deps.ItemSelected += i => OnDependencySelected((int)i);
		left.AddChild(_deps);

		_preview = new TextureRect
		{
			CustomMinimumSize = new Vector2(0, 120),
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
			StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered
		};
		left.AddChild(_preview);

		_info = new Label { AutowrapMode = TextServer.AutowrapMode.Arbitrary, SizeFlagsHorizontal = SizeFlags.ExpandFill };
		var infoScroll = new ScrollContainer { CustomMinimumSize = new Vector2(0, 150), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
		infoScroll.AddChild(_info);
		left.AddChild(infoScroll);

		BuildView(root);

		_dialog = new FileDialog { FileMode = FileDialog.FileModeEnum.OpenFile, Access = FileDialog.AccessEnum.Filesystem, UseNativeDialog = true };
		_dialog.AddFilter("*.ckd", "Cooked files");
		_dialog.FileSelected += LoadScene;
		AddChild(_dialog);

		_rootDialog = new FileDialog { FileMode = FileDialog.FileModeEnum.OpenDir, Access = FileDialog.AccessEnum.Filesystem, UseNativeDialog = true };
		_rootDialog.DirSelected += SetAssetRoot;
		AddChild(_rootDialog);

		_info.Text = "Open an .isc.ckd to begin.\nLeft drag: orbit | right/middle drag: pan | wheel: zoom | click: select";
		UpdateCamera();
	}

	static void AddViewButton(HBoxContainer bar, string text, string tip, Action action)
	{
		var button = new Button { Text = text, TooltipText = tip };
		button.Pressed += action;
		bar.AddChild(button);
	}

	// ------------------------------------------------------------------ 3D view

	void BuildView(Control parent)
	{
		_view = new Control
		{
			SizeFlagsHorizontal = SizeFlags.ExpandFill,
			SizeFlagsVertical = SizeFlags.ExpandFill,
			ClipContents = true,
			CustomMinimumSize = new Vector2(300, 200)
		};
		parent.AddChild(_view);

		_viewContainer = new SubViewportContainer { Stretch = true, MouseFilter = MouseFilterEnum.Stop };
		_viewContainer.SetAnchorsPreset(LayoutPreset.FullRect);
		_view.AddChild(_viewContainer);

		_viewport = new SubViewport
		{
			OwnWorld3D = true,
			RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
			Msaa3D = Viewport.Msaa.Msaa4X,
			Size = new Vector2I(800, 600)
		};
		_viewContainer.AddChild(_viewport);

		var environment = new Godot.Environment
		{
			BackgroundMode = Godot.Environment.BGMode.Color,
			BackgroundColor = new Color(0.11f, 0.12f, 0.15f),
			AmbientLightSource = Godot.Environment.AmbientSource.Color,
			AmbientLightColor = Colors.White
		};
		_viewport.AddChild(new WorldEnvironment { Environment = environment });

		var world = new Node3D { Name = "World" };
		_viewport.AddChild(world);

		_itemsRoot = new Node3D { Name = "Items" };
		world.AddChild(_itemsRoot);
		world.AddChild(BuildAxes());

		_camera = new Camera3D { Fov = 50f, Current = true };
		world.AddChild(_camera);

		// Name tags are drawn on top of the 3D view, in screen space.
		_selectTag = MakeTag(new Color(1f, 0.55f, 0.55f));
		_hoverTag = MakeTag(new Color(1f, 1f, 1f));
		_view.AddChild(_selectTag);
		_view.AddChild(_hoverTag);

		_viewContainer.GuiInput += OnViewInput;
		_viewContainer.MouseExited += () => { _hoverItem = null; };
	}

	static Label MakeTag(Color color)
	{
		var tag = new Label { Visible = false, MouseFilter = MouseFilterEnum.Ignore };
		tag.AddThemeColorOverride("font_color", color);
		tag.AddThemeColorOverride("font_outline_color", Colors.Black);
		tag.AddThemeConstantOverride("outline_size", 4);
		return tag;
	}

	// X = red, Y = green, Z (depth, towards the camera in the front view) = blue.
	static MeshInstance3D BuildAxes()
	{
		var mesh = new ImmediateMesh();
		mesh.SurfaceBegin(Mesh.PrimitiveType.Lines);

		void Line(Vector3 to, Color color)
		{
			mesh.SurfaceSetColor(color);
			mesh.SurfaceAddVertex(Vector3.Zero);
			mesh.SurfaceSetColor(color);
			mesh.SurfaceAddVertex(to);
		}

		Line(new Vector3(5, 0, 0), new Color(1f, 0.3f, 0.3f));
		Line(new Vector3(0, 5, 0), new Color(0.3f, 1f, 0.3f));
		Line(new Vector3(0, 0, 5), new Color(0.4f, 0.5f, 1f));
		mesh.SurfaceEnd();

		var material = new StandardMaterial3D
		{
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			VertexColorUseAsAlbedo = true,
			NoDepthTest = true
		};

		return new MeshInstance3D { Mesh = mesh, MaterialOverride = material, Name = "Axes" };
	}

	void SetAngles(float yaw, float pitch)
	{
		_yaw = yaw;
		_pitch = pitch;
		UpdateCamera();
	}

	void UpdateCamera()
	{
		if (_camera == null || !_camera.IsInsideTree())
			return;

		_dist = Mathf.Clamp(_dist, 0.5f, 20000f);
		_pitch = Mathf.Clamp(_pitch, -1.55f, 1.55f);

		var direction = new Vector3(
			Mathf.Cos(_pitch) * Mathf.Sin(_yaw),
			Mathf.Sin(_pitch),
			Mathf.Cos(_pitch) * Mathf.Cos(_yaw));

		bool ortho = _ortho != null && _ortho.ButtonPressed;
		_camera.Projection = ortho ? Camera3D.ProjectionType.Orthogonal : Camera3D.ProjectionType.Perspective;

		if (ortho)
			_camera.Size = 2f * _dist * Mathf.Tan(Mathf.DegToRad(_camera.Fov * 0.5f));

		_camera.Near = Mathf.Max(0.05f, _dist * 0.02f);
		_camera.Far = _dist * 60f + 2000f;
		_camera.LookAtFromPosition(_target + direction * _dist, _target, Vector3.Up);
	}

	static float Percentile(List<float> sorted, float p) =>
		sorted[Mathf.Clamp((int)Mathf.Round(p * (sorted.Count - 1)), 0, sorted.Count - 1)];

	// Frames the middle 90% of the items so a few far-away actors do not shrink everything.
	void FitView()
	{
		var items = _all.Where(i => i.Shown && i.IsFrieze && i.Node != null && i.Node.Visible).ToList();
		if (items.Count == 0) items = _all.Where(i => i.Shown && !i.IsSubScene).ToList();
		if (items.Count == 0) items = _all.Where(i => i.Shown).ToList();
		if (items.Count == 0) return;

		var xs = items.Select(i => i.X).OrderBy(v => v).ToList();
		var ys = items.Select(i => i.Y).OrderBy(v => v).ToList();
		var zs = items.Select(i => i.Z * _zScale).OrderBy(v => v).ToList();

		float x0 = Percentile(xs, 0.05f), x1 = Percentile(xs, 0.95f);
		float y0 = Percentile(ys, 0.05f), y1 = Percentile(ys, 0.95f);

		_target = new Vector3((x0 + x1) / 2f, (y0 + y1) / 2f, (Percentile(zs, 0.05f) + Percentile(zs, 0.95f)) / 2f);

		Vector2 size = _viewContainer.Size;
		float aspect = size.Y > 1f ? size.X / size.Y : 1.5f;
		float halfHeight = Mathf.Max((y1 - y0) / 2f, (x1 - x0) / 2f / aspect);
		float distance = Mathf.Max(halfHeight, 3f) / Mathf.Tan(Mathf.DegToRad(_camera.Fov * 0.5f)) * 1.25f;

		_dist = distance;
		UpdateCamera();
	}

	void FocusSelected()
	{
		if (_selectedItem?.Node == null) return;

		float size = Mathf.Max(_selectedItem.Half.X, _selectedItem.Half.Y) * 2f;
		_target = _selectedItem.Node.GlobalPosition;
		_dist = Mathf.Clamp(size * 2.5f, 8f, 400f);
		UpdateCamera();
	}

	void OnZScaleChanged(double value)
	{
		_zScale = (float)value;
		_zLabel.Text = "Depth x" + _zScale.ToString("0");

		foreach (Item item in _all)
		{
			if (item.Node != null)
				item.Node.Position = new Vector3(item.X, item.Y, item.Z * _zScale);
		}
	}

	// ------------------------------------------------------------------ 3D items

	void ClearItemNodes()
	{
		foreach (Node child in _itemsRoot.GetChildren())
			child.QueueFree();
	}

	// One global back-to-front order for everything. Render priority only has 256 steps (the old
	// round(Z * 8) merged nearby layers and clamped everything past |Z| = 15), so priority stays 0
	// and the order comes from SortingOffset instead: a larger offset is drawn later (on top).
	const float RankStep = 1000f;

	void AssignDrawOrder()
	{
		// A frieze is layered at its own world Z by default. Ground friezes carry baked vertex depths of up to 7.5
		// (groundsandy: Z -7.5, vertices 0..7.5), so using the middle of the mesh put floors in front of the props
		// standing on them. The toggle restores the old key (Center.Z = middle of the baked vertex depth).
		// OrderBy is stable, so equal depths keep their file order (friezes before actors).
		bool centre = _sortCentre != null && _sortCentre.ButtonPressed;
		var ordered = _all.OrderBy(i => i.Z + (centre ? i.Center.Z : 0f)).ThenBy(i => i.IsFrieze ? 0 : 1).ToList();

		for (int rank = 0; rank < ordered.Count; rank++)
		{
			Item item = ordered[rank];
			item.Rank = rank;
			if (item.Body != null) SetDrawOrder(item.Body, rank * RankStep);

			for (int k = 0; k < item.Layers.Count; k++)
				SetDrawOrder(item.Layers[k], rank * RankStep + k);
		}
	}

	static void SetDrawOrder(MeshInstance3D instance, float offset)
	{
		instance.SortingUseAabbCenter = false;
		instance.SortingOffset = offset;
	}

	// A mesh instance sorts as one object, so each texture run of an actor gets its own instance.
	static void SetActorDraws(Item item, List<ActorPoser.PatchDraw> draws)
	{
		if (item.Body == null) return;
		List<ArrayMesh> meshes = BuildActorMeshes(draws, item.Model);
		item.Body.Mesh = null;

		while (item.Layers.Count < meshes.Count)
		{
			var layer = new MeshInstance3D();
			item.Body.AddChild(layer);
			item.Layers.Add(layer);
		}

		for (int k = 0; k < item.Layers.Count; k++)
		{
			item.Layers[k].Mesh = k < meshes.Count ? meshes[k] : null;
			SetDrawOrder(item.Layers[k], item.Rank * RankStep + k);
		}
	}

	void BuildItemNode(Item item)
	{
		var node = new Node3D
		{
			Position = new Vector3(item.X, item.Y, item.Z * _zScale),
			Rotation = new Vector3(0f, 0f, item.Angle),
			Scale = item.Frieze != null && item.Frieze.HasMesh
				? new Vector3((item.Flipped ? -1f : 1f) * (item.ScaleX == 0f ? 1f : item.ScaleX), item.ScaleY == 0f ? 1f : item.ScaleY, 1f)
				: new Vector3(item.Flipped ? -1f : 1f, 1f, 1f)
		};

		var material = new StandardMaterial3D
		{
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
			CullMode = BaseMaterial3D.CullModeEnum.Disabled
		};

		Mesh mesh;

		if (item.Frieze != null && item.Frieze.HasMesh)
		{
			mesh = BuildFriezeMesh(item.Frieze, out Vector3 half, out Vector3 center);
			item.Half = half;
			item.Center = center;
			material.VertexColorUseAsAlbedo = true;
			material.TextureRepeat = true;   // frieze UVs run past 0..1 (tiling)
		}
		else if (item.IsFrieze)
		{
			mesh = new BoxMesh { Size = new Vector3(0.6f, 0.6f, 0.6f) };
			item.Half = new Vector3(0.3f, 0.3f, 0.3f);
		}
		else
		{
			float w = Mathf.Max(Mathf.Abs(item.ScaleX), 0.3f);
			float h = Mathf.Max(Mathf.Abs(item.ScaleY), 0.3f);
			mesh = new BoxMesh { Size = new Vector3(w, h, 0.2f) };
			item.Half = new Vector3(w / 2f, h / 2f, 0.1f);
		}

		var body = new MeshInstance3D { Mesh = mesh, MaterialOverride = material };
		node.AddChild(body);
		_itemsRoot.AddChild(node);

		item.Node = node;
		item.Body = body;
		item.Material = material;
		item.Texture = null;
		UpdateItemLook(item);
	}

	// Builds the baked frieze mesh as-is. UbiArt UVs are DirectX style (v = 0 at the top), which
	// matches how Godot samples a DDS-loaded image, so no flip is needed. ARGB -> Color.
	static ArrayMesh BuildFriezeMesh(SceneFrieze frieze, out Vector3 half, out Vector3 center)
	{
		int count = frieze.Vertices.Count;
		var positions = new Vector3[count];
		var uvs = new Vector2[count];
		var colors = new Color[count];
		Vector3 min = new(float.MaxValue, float.MaxValue, float.MaxValue);
		Vector3 max = new(float.MinValue, float.MinValue, float.MinValue);

		for (int i = 0; i < count; i++)
		{
			FriezeVertex v = frieze.Vertices[i];
			positions[i] = new Vector3(v.X, v.Y, v.Z);
			uvs[i] = new Vector2(v.U, v.V);
			// vertex colour times the frieze's own colour factor (fog / light / fill friezes get their tint and opacity there)
			colors[i] = new Color(
				((v.Argb >> 16) & 0xFF) / 255f * frieze.ColorR,
				((v.Argb >> 8) & 0xFF) / 255f * frieze.ColorG,
				(v.Argb & 0xFF) / 255f * frieze.ColorB,
				((v.Argb >> 24) & 0xFF) / 255f * frieze.ColorA);

			min = new Vector3(Mathf.Min(min.X, v.X), Mathf.Min(min.Y, v.Y), Mathf.Min(min.Z, v.Z));
			max = new Vector3(Mathf.Max(max.X, v.X), Mathf.Max(max.Y, v.Y), Mathf.Max(max.Z, v.Z));
		}

		half = (max - min) / 2f;
		center = (max + min) / 2f;

		var arrays = new Godot.Collections.Array();
		arrays.Resize((int)Mesh.ArrayType.Max);
		arrays[(int)Mesh.ArrayType.Vertex] = positions;
		arrays[(int)Mesh.ArrayType.TexUV] = uvs;
		arrays[(int)Mesh.ArrayType.Color] = colors;
		arrays[(int)Mesh.ArrayType.Index] = frieze.Indices.ToArray();

		var mesh = new ArrayMesh();
		mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
		return mesh;
	}

	void UpdateItemLook(Item item)
	{
		if (item.Material == null) return;

		bool selected = ReferenceEquals(item, _selectedItem);

		if (item.Texture != null)
		{
			item.Material.AlbedoTexture = item.Texture;
			item.Material.AlbedoColor = new Color(1f, 1f, 1f, 1f);   // selection is shown by the outline, not by tinting
		}
		else
		{
			item.Material.AlbedoTexture = null;
			Color color = item.IsFrieze ? FriezeColor : item.IsSubScene ? SubSceneColor : ActorColor;
			item.Material.AlbedoColor = selected ? new Color(1f, 0.2f, 0.2f, 0.65f) : color;
		}

		// Only untextured placeholders are forced on top when selected; real art keeps its place in the order.
		bool onTop = selected && item.Texture == null;
		item.Material.NoDepthTest = onTop;
		// Draw order comes from AssignDrawOrder; priority only lifts a selected placeholder.
		item.Material.RenderPriority = onTop ? 127 : 0;

		UpdateOutline(item, selected);
	}

	// Wire box around the selected item, drawn over everything.
	void UpdateOutline(Item item, bool selected)
	{
		if (item.Node == null) return;

		if (!selected)
		{
			if (item.Outline != null) item.Outline.Visible = false;
			return;
		}

		if (item.Outline == null)
		{
			item.Outline = new MeshInstance3D
			{
				Name = "Outline",
				MaterialOverride = new StandardMaterial3D
				{
					ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
					AlbedoColor = new Color(1f, 0.25f, 0.25f),
					NoDepthTest = true,
					RenderPriority = 127
				}
			};
			item.Node.AddChild(item.Outline);
		}

		Vector3 h = new(Mathf.Max(item.Half.X, 0.05f), Mathf.Max(item.Half.Y, 0.05f), Mathf.Max(item.Half.Z, 0.05f));
		Vector3 c = item.Center;
		var mesh = new ImmediateMesh();
		mesh.SurfaceBegin(Mesh.PrimitiveType.Lines);

		for (int i = 0; i < 8; i++)
		{
			Vector3 a = c + new Vector3((i & 1) == 0 ? -h.X : h.X, (i & 2) == 0 ? -h.Y : h.Y, (i & 4) == 0 ? -h.Z : h.Z);

			for (int bit = 1; bit <= 4; bit <<= 1)
			{
				if ((i & bit) != 0) continue;   // each edge once, from its low end
				int j = i | bit;
				Vector3 b = c + new Vector3((j & 1) == 0 ? -h.X : h.X, (j & 2) == 0 ? -h.Y : h.Y, (j & 4) == 0 ? -h.Z : h.Z);
				mesh.SurfaceAddVertex(a);
				mesh.SurfaceAddVertex(b);
			}
		}

		mesh.SurfaceEnd();
		item.Outline.Mesh = mesh;
		item.Outline.Visible = true;
	}

	// Shows the texture on a quad that keeps the texture's aspect ratio; null restores the box.
	void ApplyTexture(Item item, Texture2D? texture)
	{
		if (item.Body == null || item.Material == null) return;
		if (item.HasModel) return;   // posed actors keep their own mesh and textures

		item.Texture = texture;

		// Friezes with a baked mesh keep their mesh; only the texture changes.
		if (item.Frieze != null && item.Frieze.HasMesh)
		{
			// Origins / Jungle Run friezes have a generated mesh sized from the texture, so rebuild it now the size is known.
			if (item.Frieze.Synthetic && texture != null)
			{
				UbiArtExplorer.Scenes.RoIscReader.RebuildMesh(item.Frieze, texture.GetWidth(), texture.GetHeight());
				if (item.Frieze.HasMesh)
				{
					item.Body.Mesh = BuildFriezeMesh(item.Frieze, out Vector3 half, out Vector3 center);
					item.Half = half;
					item.Center = center;
				}
			}

			UpdateItemLook(item);
			return;
		}

		if (texture != null)
		{
			float height = Mathf.Max(Mathf.Abs(item.ScaleY), 1f);
			if (item.IsFrieze) height = 1f;

			float aspect = texture.GetHeight() > 0 ? (float)texture.GetWidth() / texture.GetHeight() : 1f;
			float width = height * aspect;

			item.Body.Mesh = new QuadMesh { Size = new Vector2(width, height) };
			item.Half = new Vector3(width / 2f, height / 2f, 0.1f);
		}
		else if (item.IsFrieze)
		{
			item.Body.Mesh = new BoxMesh { Size = new Vector3(0.6f, 0.6f, 0.6f) };
			item.Half = new Vector3(0.3f, 0.3f, 0.3f);
		}
		else
		{
			float w = Mathf.Max(Mathf.Abs(item.ScaleX), 0.3f);
			float h = Mathf.Max(Mathf.Abs(item.ScaleY), 0.3f);
			item.Body.Mesh = new BoxMesh { Size = new Vector3(w, h, 0.2f) };
			item.Half = new Vector3(w / 2f, h / 2f, 0.1f);
		}

		UpdateItemLook(item);
	}

	// ------------------------------------------------------------------ picking + camera input

	void OnViewInput(InputEvent e)
	{
		if (e is InputEventMouseButton mb)
		{
			if (mb.ButtonIndex == MouseButton.WheelUp || mb.ButtonIndex == MouseButton.WheelDown)
			{
				_dist *= mb.ButtonIndex == MouseButton.WheelUp ? 0.88f : 1f / 0.88f;
				UpdateCamera();
				_viewContainer.AcceptEvent();
			}
			else if (mb.ButtonIndex == MouseButton.Left)
			{
				if (mb.Pressed)
				{
					_orbiting = true;
					_dragMoved = false;
					_pressPosition = mb.Position;
				}
				else
				{
					_orbiting = false;

					if (!_dragMoved)
						PickAt(mb.Position);
				}
			}
			else if (mb.ButtonIndex == MouseButton.Right || mb.ButtonIndex == MouseButton.Middle)
			{
				_panning = mb.Pressed;
			}
		}
		else if (e is InputEventMouseMotion mm)
		{
			if (_orbiting)
			{
				if (!_dragMoved && mm.Position.DistanceTo(_pressPosition) > 4f)
					_dragMoved = true;

				if (_dragMoved)
				{
					_yaw -= mm.Relative.X * 0.006f;
					_pitch += mm.Relative.Y * 0.006f;
					UpdateCamera();
				}
			}
			else if (_panning)
			{
				float height = Mathf.Max(_viewContainer.Size.Y, 1f);
				float unitsPerPixel = 2f * _dist * Mathf.Tan(Mathf.DegToRad(_camera.Fov * 0.5f)) / height;
				Basis basis = _camera.GlobalTransform.Basis;

				_target += (-basis.X * mm.Relative.X + basis.Y * mm.Relative.Y) * unitsPerPixel;
				UpdateCamera();
			}
			else
			{
				_hoverItem = Raycast(mm.Position);
			}
		}
	}

	// Nearest visible item under the screen position (ray vs. each item's oriented box).
	Item? Raycast(Vector2 screen)
	{
		Vector3 origin = _camera.ProjectRayOrigin(screen);
		Vector3 direction = _camera.ProjectRayNormal(screen);

		Item? best = null;
		float bestDistance = float.MaxValue;

		foreach (Item item in _all)
		{
			if (!item.Shown || item.Node == null || !item.Node.Visible) continue;

			Transform3D inverse = item.Node.GlobalTransform.AffineInverse();
			Vector3 localOrigin = inverse * origin - item.Center;
			Vector3 localDirection = inverse.Basis * direction;

			// Thin boxes are hard to hit, so give every item a minimum pick size.
			Vector3 half = new(
				Mathf.Max(item.Half.X, 0.3f),
				Mathf.Max(item.Half.Y, 0.3f),
				Mathf.Max(item.Half.Z, 0.3f));

			if (RayBox(localOrigin, localDirection, half, out float t) && t < bestDistance)
			{
				bestDistance = t;
				best = item;
			}
		}

		return best;
	}

	static bool RayBox(Vector3 origin, Vector3 direction, Vector3 half, out float distance)
	{
		float tMin = 0f, tMax = float.MaxValue;
		distance = 0f;

		for (int axis = 0; axis < 3; axis++)
		{
			float o = origin[axis], d = direction[axis], h = half[axis];

			if (Mathf.Abs(d) < 1e-8f)
			{
				if (Mathf.Abs(o) > h) return false;
				continue;
			}

			float t1 = (-h - o) / d, t2 = (h - o) / d;
			if (t1 > t2) (t1, t2) = (t2, t1);

			tMin = Mathf.Max(tMin, t1);
			tMax = Mathf.Min(tMax, t2);
			if (tMin > tMax) return false;
		}

		distance = tMin;
		return true;
	}

	void PickAt(Vector2 screen)
	{
		Item? hit = Raycast(screen);
		if (hit == null) return;

		int index = _shown.IndexOf(hit);
		if (index < 0) return;

		_list.Select(index);
		_list.EnsureCurrentIsVisible();
		SelectShown(index, fromList: false);
	}

	public override void _Process(double delta)
	{
		AnimateActors(delta);
		PlaceTag(_selectTag, _selectedItem, alwaysShow: true);
		PlaceTag(_hoverTag, ReferenceEquals(_hoverItem, _selectedItem) ? null : _hoverItem, alwaysShow: false);
	}

	void PlaceTag(Label tag, Item? item, bool alwaysShow)
	{
		if (item?.Node == null || !item.Shown || _camera == null || !_camera.IsInsideTree())
		{
			tag.Visible = false;
			return;
		}

		Vector3 world = item.Node.GlobalPosition;

		if (_camera.IsPositionBehind(world))
		{
			tag.Visible = false;
			return;
		}

		tag.Text = item.Name;
		tag.Position = _camera.UnprojectPosition(world) + new Vector2(10f, -22f);
		tag.Visible = true;
	}

	// ------------------------------------------------------------------ settings

	void LoadSettings()
	{
		var cfg = new ConfigFile();
		if (cfg.Load(SettingsPath) == Error.Ok)
			_assetRoot = cfg.GetValue("scene", "asset_root", "").AsString();
	}

	void SaveSettings()
	{
		var cfg = new ConfigFile();
		cfg.Load(SettingsPath);
		cfg.SetValue("scene", "asset_root", _assetRoot);
		cfg.Save(SettingsPath);
	}

	void UpdateRootLabel()
	{
		if (_assetRoot.Length == 0)
			_rootLabel.Text = "Asset folder: not set";
		else
			_rootLabel.Text = "Asset folder: " + _assetRoot + (_indexed ? " (" + _index.FileCount + " files)" : "");
	}

	void SetAssetRoot(string dir)
	{
		_assetRoot = dir;
		_indexed = false;
		_assetCache.Clear();
		_textureCache.Clear();
		_actorLoader = null;
		SaveSettings();
		UpdateRootLabel();
		ShowAssets();
	}

	// The folder that contains world/ or enginedata/, found by walking up from the scene file.
	static string GuessRoot(string scenePath)
	{
		string? start = Path.GetDirectoryName(scenePath);

		for (string? dir = start; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
		{
			if (Directory.Exists(Path.Combine(dir, "world")) || Directory.Exists(Path.Combine(dir, "enginedata")))
				return dir;
		}

		return start ?? "";
	}

	bool EnsureIndex()
	{
		if (_assetRoot.Length == 0 || !Directory.Exists(_assetRoot))
			return false;

		if (!_indexed)
		{
			_index.Build(_assetRoot);
			_indexed = true;
			UpdateRootLabel();
		}

		return true;
	}

	// ------------------------------------------------------------------ loading

	void LoadScene(string path)
	{
		try
		{
			byte[] bytes = File.ReadAllBytes(path);
			bool origins = RoIscReader.LooksLikeOrigins(bytes);   // Rayman Origins / Jungle Run (.act templates)
			SceneData scene = origins ? RoIscReader.ReadScene(bytes) : ISCReader.Read(bytes);
			_originsScene = origins;

			_sceneVersion++;
			_scene = scene;
			_path = path;
			_selectedItem = null;
			_hoverItem = null;

			_all.Clear();
			ClearItemNodes();

			foreach (var a in _scene.Actors)
			{
				_all.Add(new Item
				{
					Name = a.Name, Source = a.TemplatePath, SourceKind = AssetKind.Template,
					IsSubScene = a.IsSubScene, Flipped = a.WorldFlipped, IsLogic = !a.IsSubScene && IsLogicTemplate(a.TemplatePath),
					X = a.WorldX, Y = a.WorldY, Z = a.WorldZ, ScaleX = a.WorldScaleX, ScaleY = a.WorldScaleY, Angle = a.WorldAngle
				});
			}

			foreach (var f in _scene.Friezes)
			{
				_all.Add(new Item
				{
					Name = f.Name, Source = f.ConfigPath, SourceKind = AssetKind.FriezeConfig,
					IsFrieze = true, Flipped = f.WorldFlipped, Frieze = f, NoGeometry = !f.HasMesh, Class = ClassifyFrieze(f.ConfigPath),
					X = f.WorldX, Y = f.WorldY, Z = f.WorldZ, ScaleX = f.WorldScaleX, ScaleY = f.WorldScaleY, Angle = f.WorldAngle
				});
			}

			foreach (Item item in _all)
				BuildItemNode(item);

			AssignDrawOrder();

			// First scene of the session: guess the asset folder from the scene's location.
			if (_assetRoot.Length == 0)
			{
				_assetRoot = GuessRoot(path);
				_indexed = false;
				SaveSettings();
			}

			_assetCache.Clear();
			UpdateRootLabel();
			_deps.Clear();
			_depRefs.Clear();
			_preview.Texture = null;

			Refresh();
			UpdateAnimPicker();
			_yaw = 0f;     // start in the 2D game view
			_pitch = 0f;
			FitView();

			_info.Text = $"{Path.GetFileName(path)}: {_scene.Actors.Count} actors " +
						 $"({_scene.Actors.Count(a => a.IsSubScene)} sub-scenes), {_scene.Friezes.Count} friezes. " +
						 (_originsScene
							 ? $"Origins / Jungle Run scene (hierarchy {(_scene.HierarchyOk ? "rebuilt" : "NOT rebuilt, positions are local")}). " +
							   "Actors are placeholder boxes; friezes are outline ribbons (not the final mesh). "
							 : "Sub-scene children are listed flat; their positions are relative to the parent, so they cluster near the origin. ") +
						 "Pick an entry to see its files, or press \"Load textures\".";

			// Textures load automatically once the asset folder is known.
			if (EnsureIndex())
			{
				LoadAllTextures(true);
				if (!_originsScene) LoadActors(false);   // the actor loader reads Legends .tpl templates only
			}
		}
		catch (Exception e) { _info.Text = "Failed to read scene: " + e.Message; GD.PushWarning(e.ToString()); }
	}

	// Friezes are real geometry; actors are placeholder boxes, so they only show when asked for
	// (or when selected).
	void UpdateNodeVisible(Item a)
	{
		if (a.Node == null) return;

		// Friezes without a baked mesh (collision-only or unknown layout) used to show as a
		// whole-texture quad; now they only appear, as a small marker box, when selected.
		bool selected = ReferenceEquals(a, _selectedItem);
		bool classShown = a.Class switch
		{
			FriezeClass.LevelDesign => _showLd.ButtonPressed,
			FriezeClass.Atmosphere => _showAtmos.ButtonPressed,
			_ => true
		};

		a.Node.Visible = a.Shown && !a.HiddenByMaterial && (classShown || selected) &&
						 ((a.IsFrieze && !a.NoGeometry) || a.HasModel || _showActors.ButtonPressed || selected);
	}

	void Refresh()
	{
		if (_scene == null) return;

		string f = _filter.Text.Trim().ToLowerInvariant();
		_shown.Clear();
		_list.Clear();

		foreach (var a in _all)
		{
			bool show = !(a.IsSubScene && !_showSub.ButtonPressed) &&
						!(a.IsFrieze && !_showFriezes.ButtonPressed) &&
						!(a.IsLogic && !_showLogic.ButtonPressed) &&
						(f.Length == 0 || a.Name.ToLowerInvariant().Contains(f) || a.Source.ToLowerInvariant().Contains(f));

			a.Shown = show;
			UpdateNodeVisible(a);
			if (!show) continue;

			_shown.Add(a);
			_list.AddItem((a.IsFrieze ? (a.NoGeometry ? "[frieze, no mesh] " : "[frieze] ") : a.IsSubScene ? "[sub] " : a.IsLogic ? "[logic] " : "") + a.Name);
		}

		int index = _selectedItem != null ? _shown.IndexOf(_selectedItem) : -1;

		if (index >= 0)
			_list.Select(index);
		else
			_selectedItem = null;
	}

	// ------------------------------------------------------------------ info + assets

	void SelectShown(int index, bool fromList)
	{
		if (index < 0 || index >= _shown.Count) return;

		Item? previous = _selectedItem;
		_selectedItem = _shown[index];

		if (previous != null) { UpdateItemLook(previous); UpdateNodeVisible(previous); }
		UpdateItemLook(_selectedItem);
		UpdateNodeVisible(_selectedItem);

		ShowInfo();
		ShowAssets();
		UpdateAnimPicker();
	}

	string _itemInfo = "";

	void ShowInfo()
	{
		if (_selectedItem == null) return;
		var a = _selectedItem;
		_info.Text = $"{a.Name}{(a.IsFrieze ? " (frieze)" : "")}\n{a.Source}\n" +
					 $"pos ({a.X:F2}, {a.Y:F2}) z {a.Z:F2} scale ({a.ScaleX:F2}, {a.ScaleY:F2}) angle {a.Angle:F2}{(a.Flipped ? " flipped" : "")}";

		if (a.IsFrieze && a.Class != FriezeClass.Normal)
			_info.Text += "\n(" + (a.Class == FriezeClass.LevelDesign ? "level-design frieze" : "fog / light frieze") + ": hidden unless its toggle is on)";

		if (a.ModelInfo.Length > 0)
			_info.Text += "\n" + a.ModelInfo;

		if (a.Frieze != null)
		{
			_info.Text += $"\ncolour factor ({a.Frieze.ColorR:F2}, {a.Frieze.ColorG:F2}, {a.Frieze.ColorB:F2}, {a.Frieze.ColorA:F2})  class {a.Class}";

			if (EnsureIndex())
			{
				string mats = string.Join(", ", GetAssets(a.Source, a.SourceKind).Deps
					.Where(m => m.Kind == AssetKind.Material)
					.Select(m => m.UbiPath.Substring(m.UbiPath.LastIndexOf('/') + 1)));
				_info.Text += "\nmaterial: " + (mats.Length > 0 ? mats : "none") +
							  (a.Material != null ? "  blend: " + a.Material.BlendMode : "") +
							  (a.HiddenByMaterial ? "  (HIDDEN: lighting-buffer material)" : "");
			}
		}

		if (a.Frieze != null)
		{
			if (a.Frieze.HasMesh)
			{
				var vs = a.Frieze.Vertices;
				_info.Text += $"\nmesh: {vs.Count} verts, {a.Frieze.Indices.Count / 3} tris, " +
							  $"u {vs.Min(v => v.U):F2}..{vs.Max(v => v.U):F2}, v {vs.Min(v => v.V):F2}..{vs.Max(v => v.V):F2}" +
							  (a.HiddenByMaterial ? "\n(hidden: lighting-buffer frieze)" : "");
			}
			else
			{
				_info.Text += "\nno baked mesh found (vertex-animated or unknown layout)";
			}
		}

		_itemInfo = _info.Text;
	}

	SourceAssets GetAssets(string source, AssetKind kind)
	{
		string key = SceneAssetResolver.Key(kind, source);

		if (!_assetCache.TryGetValue(key, out SourceAssets? assets))
		{
			assets = SceneAssetResolver.Gather(source, kind, _index);
			_assetCache[key] = assets;
		}

		return assets;
	}

	void ShowAssets()
	{
		_deps.Clear();
		_depRefs.Clear();
		_preview.Texture = null;

		if (_selectedItem == null) return;
		var item = _selectedItem;
		if (item.Source.Length == 0) return;

		if (!EnsureIndex())
		{
			_info.Text += "\n\nSet the asset folder (\"Asset folder...\") to find this item's files.";
			return;
		}

		SourceAssets assets = GetAssets(item.Source, item.SourceKind);

		AddDependencyRow(assets.Source);
		foreach (AssetRef dep in assets.Deps) AddDependencyRow(dep);

		if (assets.Error.Length > 0) _info.Text += "\n" + assets.Error;

		// Show the first texture that exists.
		for (int i = 0; i < _depRefs.Count; i++)
		{
			if (_depRefs[i].Kind == AssetKind.Texture && _depRefs[i].Found)
			{
				_deps.Select(i);
				OnDependencySelected(i);
				break;
			}
		}
	}

	void AddDependencyRow(AssetRef asset)
	{
		string file = asset.UbiPath.Substring(asset.UbiPath.LastIndexOf('/') + 1);
		string text = (asset.Found ? "OK   " : "MISS ") + "[" + asset.Kind + "] " + file +
					  (asset.Guessed ? " (derived from pack)" : "") + (asset.Ambiguous ? " (several matches)" : "");

		int index = _deps.AddItem(text);
		_deps.SetItemTooltip(index, asset.UbiPath);
		if (!asset.Found) _deps.SetItemCustomFgColor(index, new Color(1f, 0.45f, 0.45f));
		_depRefs.Add(asset);
	}

	void OnDependencySelected(int index)
	{
		if (index < 0 || index >= _depRefs.Count) return;
		AssetRef asset = _depRefs[index];

		_info.Text = (_selectedItem != null && _itemInfo.Length > 0 ? _itemInfo + "\n\n" : "") + asset.UbiPath + "\n" +
					 (asset.Found ? asset.FilePath : "Not found under " + _assetRoot) +
					 (asset.Ambiguous ? "\nSeveral files have this name; the one with the closest folder was used." : "");

		_preview.Texture = asset.Kind == AssetKind.Texture && asset.Found ? LoadTexture(asset) : null;

		if (asset.Kind == AssetKind.Texture && asset.Found && _preview.Texture == null)
			_info.Text += "\nThe texture could not be decoded: " + SceneTextureLoader.LastError;
	}

	Texture2D? LoadTexture(AssetRef asset) => LoadTextureFile(asset.FilePath!);

	Texture2D? LoadTextureFile(string file)
	{

		if (!_textureCache.TryGetValue(file, out Texture2D? texture))
		{
			texture = SceneTextureLoader.Load(file);
			if (texture != null) _textureCache[file] = texture;   // failures are retried, and keep LastError fresh
		}

		return texture;
	}

	// Gives every item the first texture found for its template / frieze config. This shows the
	// template's texture page on a quad (an atlas shows all of its parts); it is not yet a render
	// of the animated actor.
	async void LoadAllTextures(bool friezesOnly = false)
	{
		if (_scene == null) { _info.Text = "Open a scene first."; return; }
		if (!EnsureIndex()) { _info.Text = "Set the asset folder first (\"Asset folder...\")."; return; }
		if (_loadingTextures) return;

		_loadingTextures = true;
		int version = _sceneVersion;

		try
		{
			var groups = _all
				.Where(i => i.Source.Length > 0 && (!friezesOnly || i.IsFrieze))
				.GroupBy(i => SceneAssetResolver.Key(i.SourceKind, i.Source))
				.ToList();

			int done = 0, templatesWithTexture = 0, itemsTextured = 0, failed = 0;
			string firstError = "";

			foreach (var group in groups)
			{
				if (version != _sceneVersion) return;

				Item first = group.First();
				SourceAssets assets = GetAssets(first.Source, first.SourceKind);
				Texture2D? texture = null;

				// Material hints (heuristic on the shader name): backlight.msh friezes only feed the
				// backlight buffer in-game, so they are not drawn here; "add" shaders blend additively.
				string materials = string.Concat(assets.Deps
					.Where(m => m.Kind == AssetKind.Material)
					.Select(m => m.UbiPath.ToLowerInvariant() + ";"));
				// backlight / frontlight fills draw white.tga into the lighting buffers, not the picture.
				bool backlightOnly = materials.Contains("/backlight.msh") || materials.Contains("/frontlight.msh") ||
									 first.Source.ToLowerInvariant().Contains("lightfill");
				bool additive = materials.Contains("add") || IsAdditiveSource(first.Source);

				foreach (Item item in group)
				{
					if (!item.IsFrieze) continue;

					item.HiddenByMaterial = backlightOnly;
					if (item.Material != null)
						item.Material.BlendMode = additive ? BaseMaterial3D.BlendModeEnum.Add : BaseMaterial3D.BlendModeEnum.Mix;

					UpdateNodeVisible(item);
				}

				foreach (AssetRef dep in assets.Deps)
				{
					if (dep.Kind != AssetKind.Texture || !dep.Found) continue;

					texture = LoadTexture(dep);
					if (texture != null) break;

					failed++;
					if (firstError.Length == 0) firstError = dep.UbiPath + ": " + SceneTextureLoader.LastError;
				}

				// Origins sky friezes: strip size comes from the config, not from the texture
				if (first.IsFrieze && first.Frieze != null && first.Frieze.Synthetic && assets.Source.FilePath != null)
				{
					try
					{
						if (RoIscReader.TryReadConfigSize(File.ReadAllBytes(assets.Source.FilePath), out float ch, out float cl))
							foreach (Item it in group)
								if (it.Frieze != null) { it.Frieze.CfgHeight = ch; it.Frieze.CfgLength = cl; }
					}
					catch (Exception) { }
				}

				if (texture != null)
				{
					templatesWithTexture++;

					foreach (Item item in group)
					{
						ApplyTexture(item, texture);
						itemsTextured++;
					}
				}

				done++;

				if (done % 3 == 0)
				{
					_info.Text = $"Loading textures {done}/{groups.Count}...";
					await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
				}
			}

			_info.Text = $"Textures: {itemsTextured} items shown with a texture ({templatesWithTexture} of " +
						 $"{groups.Count} templates have one on disk). Items without a texture stay as boxes.\n\n" +
						 (failed > 0 ? failed + " textures failed to decode. First: " + firstError : "No decode errors.");
		}
		catch (Exception e)
		{
			_info.Text = "Texture loading failed: " + e.Message;
			GD.PushWarning(e.ToString());
		}
		finally
		{
			_loadingTextures = false;
		}
	}

	void ClearTextures()
	{
		foreach (Item item in _all)
			ApplyTexture(item, null);
	}

	// ------------------------------------------------------------------ actors

	// Poses every drawable actor at frame 0 of its default animation and replaces its placeholder box.
	async void LoadActors(bool manual)
	{
		if (_originsScene) { if (manual) _info.Text = "Origins / Jungle Run actors (.act) are not supported yet: they stay placeholder boxes."; return; }
		if (_scene == null) { if (manual) _info.Text = "Open a scene first."; return; }
		if (!EnsureIndex()) { if (manual) _info.Text = "Set the asset folder first (\"Asset folder...\")."; return; }
		if (_loadingActors) return;

		_loadingActors = true;
		int version = _sceneVersion;

		try
		{
			ActorLoader loader = _actorLoader ??= new ActorLoader(_index, LoadTextureFile);
			int built = 0, failed = 0, step = 0;
			var reasons = new Dictionary<string, int>();
			var failedTemplates = new SortedSet<string>();

			foreach (Item item in _all.ToList())
			{
				if (version != _sceneVersion) return;
				if (item.IsFrieze || item.IsSubScene || item.IsLogic || item.HasModel || item.Source.Length == 0) continue;

				ActorModel model = loader.Get(item.Source);

				if (!model.Ok)
				{
					item.ModelInfo = "no model: " + model.Error + (model.Notes.Count > 0 ? "\n" + string.Join("\n", model.Notes) : "");
					failed++;
					reasons[model.Error] = reasons.TryGetValue(model.Error, out int n) ? n + 1 : 1;
					if (model.Template != null) failedTemplates.Add(item.Source + " -> " + model.Error);
					continue;
				}

				ApplyModel(item, model);
				built++;

				if (++step % 3 == 0)
					await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
			}

			string breakdown = string.Join("\n", reasons.OrderByDescending(r => r.Value).Take(4).Select(r => "  " + r.Value + "x " + r.Key));
			string detail = string.Join("\n", failedTemplates.Take(6).Select(t => "  " + t));
			string report = "Actors: " + built + " posed, " + failed + " without a model." + (breakdown.Length > 0 ? "\n" + breakdown : "") +
							(detail.Length > 0 ? "\nTemplates with an animation component that failed:\n" + detail : "");

			GD.Print(report);
			if (manual || built > 0 || failedTemplates.Count > 0) _info.Text = report;
			UpdateAnimPicker();
		}
		catch (Exception e)
		{
			_info.Text = "Actor loading failed: " + e.Message;
			GD.PushWarning(e.ToString());
		}
		finally
		{
			_loadingActors = false;
		}
	}

	void ApplyModel(Item item, ActorModel model)
	{
		if (item.Body == null || item.Node == null || model.Template == null) return;

		item.Body.MaterialOverride = null;   // every surface carries its own material
		item.Model = model;                  // before SetActorDraws: the meshes need the model's blend info
		SetActorDraws(item, model.Draws);
		item.HasModel = true;

		Vector3 half = (model.Max - model.Min) / 2f;
		item.Half = new Vector3(Mathf.Max(half.X, 0.05f), Mathf.Max(half.Y, 0.05f), 0.1f);
		item.Center = (model.Max + model.Min) / 2f;

		// ubi-canvas: actor scale times the template's scale, flipped when the instance or the template says so.
		ActorTemplateInfo info = model.Template;
		float sx = (item.ScaleX == 0f ? 1f : item.ScaleX) * info.ScaleX;
		float sy = (item.ScaleY == 0f ? 1f : item.ScaleY) * info.ScaleY;
		bool flip = item.Flipped ^ info.Flip;
		item.Node.Scale = new Vector3((flip ? -1f : 1f) * sx, sy, 1f);

		item.ModelInfo = "model: " + model.AnimationName + " (" + (model.AnimationIsDefault ? "template default" : "guessed or chosen") + ", " +
						 model.AnimationChoices.Count + " animations) frame 0, " + model.Draws.Count + " patches, size " +
						 (model.Max.X - model.Min.X).ToString("F2") + " x " + (model.Max.Y - model.Min.Y).ToString("F2") +
						 "\ntemplate scale (" + info.ScaleX.ToString("F2") + ", " + info.ScaleY.ToString("F2") + ")" + (info.Flip ? " flip" : "") +
						 (model.Notes.Count > 0 ? "\n" + string.Join("\n", model.Notes) : "");

		UpdateNodeVisible(item);
	}

	// One mesh per run of patches that share a texture, in draw order (back to front). Each patch keeps its
	// bone alpha (fades, hidden alternates) as vertex alpha, like the animation preview does; textures of
	// additive banks (glows, fx) are blended additively.
	static List<ArrayMesh> BuildActorMeshes(List<ActorPoser.PatchDraw> draws, ActorModel? model)
	{
		var meshes = new List<ArrayMesh>();
		int index = 0;

		while (index < draws.Count)
		{
			Texture2D texture = draws[index].Texture;
			bool additive = model != null && model.AdditiveTextures.Contains(texture);

			var surface = new SurfaceTool();
			surface.Begin(Mesh.PrimitiveType.Triangles);
			surface.SetMaterial(new StandardMaterial3D
			{
				AlbedoTexture = texture,
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
				CullMode = BaseMaterial3D.CullModeEnum.Disabled,
				Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
				VertexColorUseAsAlbedo = true,
				BlendMode = additive ? BaseMaterial3D.BlendModeEnum.Add : BaseMaterial3D.BlendModeEnum.Mix
			});

			while (index < draws.Count && ReferenceEquals(draws[index].Texture, texture))
			{
				var draw = draws[index];
				var tint = new Color(1f, 1f, 1f, draw.Alpha);

				for (int i = 0; i < draw.Vertices.Count; i++)
				{
					surface.SetColor(tint);
					surface.SetUV(draw.UVs[i]);
					surface.AddVertex(draw.Vertices[i]);
				}

				index++;
			}

			meshes.Add(surface.Commit());
		}

		return meshes;
	}

	// ------------------------------------------------------------------ animation picker

	// Fills the dropdown with the animations of the selected actor's template.
	void UpdateAnimPicker()
	{
		if (_animPicker == null) return;

		_suppressAnimPick = true;
		_animPicker.Clear();

		ActorModel? model = _selectedItem?.Model;

		if (model == null || model.Template == null || model.AnimationChoices.Count == 0)
		{
			_animPicker.Disabled = true;
			_suppressAnimPick = false;
			return;
		}

		string? defaultPath = model.Template.DefaultAnimationPath;
		int current = 0;

		for (int i = 0; i < model.AnimationChoices.Count; i++)
		{
			string path = model.AnimationChoices[i];
			string name = path.Substring(path.LastIndexOf('/') + 1);
			if (name.EndsWith(".anm", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);

			_animPicker.AddItem(name + (defaultPath != null && path == defaultPath ? "  (default)" : ""));

			if (string.Equals(path, model.AnimationPath, StringComparison.OrdinalIgnoreCase)) current = i;
		}

		_animPicker.Select(current);
		_animPicker.Disabled = false;
		_suppressAnimPick = false;
	}

	// Re-poses every copy of the selected actor's template with the picked animation.
	void OnAnimationPicked(long index)
	{
		Item? selected = _selectedItem;
		if (_suppressAnimPick || selected == null || selected.Model == null || _actorLoader == null) return;

		List<string> choices = selected.Model.AnimationChoices;
		if (index < 0 || index >= choices.Count) return;

		string source = selected.Source;
		ActorModel? model = _actorLoader.Reanimate(source, choices[(int)index]);

		if (model == null)
		{
			_info.Text = "That animation could not be loaded: " + choices[(int)index];
			UpdateAnimPicker();
			return;
		}

		foreach (Item other in _all)
		{
			if (other.Model == null || !string.Equals(other.Source, source, StringComparison.OrdinalIgnoreCase)) continue;

			other.LastTick = -1;
			ApplyModel(other, model);
		}

		ShowInfo();
		UpdateAnimPicker();
	}

	// Animate off: back to the frame 0 pose, and the next start begins at frame 0 again.
	void ResetPoses()
	{
		_animClock = 0;

		foreach (Item item in _all)
		{
			if (item.Model == null || item.Body == null) continue;

			item.LastTick = -1;
			SetActorDraws(item, item.Model.Draws);
		}
	}

	// ------------------------------------------------------------------ actor animation

	const float AnimFps = 60f;          // animation frames per second (same default as the preview)
	const float AnimTickHz = 15f;       // how often a pose is rebuilt
	const double AnimBudgetMs = 6.0;    // time spent rebuilding meshes per frame

	// Rebuilds the meshes of posed actors that are in view for the current tick. Copies of one template
	// share a single pose per tick (ActorModel caches it); the mesh is rebuilt per copy because its render
	// priority comes from the copy's depth. Work is spread over frames by the time budget.
	void AnimateActors(double delta)
	{
		if (_animate == null || !_animate.ButtonPressed || _scene == null) return;
		if (_camera == null || !_camera.IsInsideTree() || _all.Count == 0) return;

		_animClock += delta;
		int tick = (int)(_animClock * AnimTickHz);
		var clock = System.Diagnostics.Stopwatch.StartNew();
		int total = _all.Count;

		for (int n = 0; n < total; n++)
		{
			int index = (_animCursor + n) % total;
			Item item = _all[index];

			if (item.Model == null || item.Body == null || item.Node == null || item.LastTick == tick) continue;
			if (!item.Node.Visible || !item.Model.CanAnimate) continue;
			if (!_camera.IsPositionInFrustum(item.Node.GlobalPosition + new Vector3(item.Center.X, item.Center.Y, 0f))) continue;

			float frame = (float)((tick / AnimTickHz * AnimFps) % item.Model.Length);
			var draws = item.Model.PoseAt(frame);
			item.LastTick = tick;

			if (draws != null && draws.Count > 0)
				SetActorDraws(item, draws);

			if (clock.Elapsed.TotalMilliseconds > AnimBudgetMs)
			{
				_animCursor = (index + 1) % total;
				return;
			}
		}
	}

	void CheckAssets()
	{
		if (_scene == null) { _info.Text = "Open a scene first."; return; }
		if (!EnsureIndex()) { _info.Text = "Set the asset folder first (\"Asset folder...\")."; return; }

		var all = SceneAssetResolver.GatherScene(_scene, _index);
		foreach (var pair in all) _assetCache[pair.Key] = pair.Value;

		string report = SceneAssetResolver.BuildReport(_path, _scene, _index, all);
		string file = ProjectSettings.GlobalizePath("user://scene_assets_report.txt");

		try { File.WriteAllText(file, report); }
		catch (Exception e) { GD.PushWarning("Could not write the asset report: " + e.Message); }

		GD.Print(report);

		string[] lines = report.Split('\n');
		_info.Text = string.Join("\n", lines.Skip(3).Take(5).Select(l => l.TrimEnd())) + "\nReport: " + file;

		ShowAssets();
	}
}
