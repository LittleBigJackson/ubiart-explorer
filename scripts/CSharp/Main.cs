using Godot;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Globalization;
using System.Text.RegularExpressions;
using UbiArtExplorer.Formats;

public partial class Main : Control
{
	private ItemList _fileList;
	private ItemList _templateList;

	private Label _selectedFileLabel;
	private Label _previewLabel;
	private Label _templateDetails;
	private Label _statusLabel;

	private Label _propertyName;
	private Label _propertyExtension;
	private Label _propertyPath;

	private UvAtlasView _uvView;
	private OptionButton _textureSelector;
	private Label _textureInfo;

	private OptionButton _animationSelector;


	private VBoxContainer _rightLayout;

	private PanelContainer _texturePanel;
	private PanelContainer _animationPanel;
	private PanelContainer _previewPanel;
	private PanelContainer _templatePanel;
	private PanelContainer _propertiesPanel;

	private SubViewport _animationViewport;
	private SubViewportContainer _animationViewportContainer;
	private AnimationPreview _animationPreview;
	private Label _animationPreviewStatus;

	private AnimPatchBank? _currentBank;
	private AnimSkeleton? _currentSkeleton;

	private readonly List<string> _assetPaths = new();
	private readonly List<string> _texturePaths = new();
	private readonly List<string> _animationPaths = new();

	private readonly Dictionary<string, AnimPatchBank> _loadedBanks =
		new(StringComparer.OrdinalIgnoreCase);

	// Every skeleton found next to the selected files, by normalized file
	// name (lower case, no .ckd), e.g. "globox_template1.skl".
	private readonly Dictionary<string, AnimSkeleton> _loadedSkeletons = new();

	// ANM path -> the skeleton file name that ANM was authored for.
	private readonly Dictionary<string, string> _animationSkeletonNames = new();

	private readonly Dictionary<string, AnimTrack> _loadedAnimations =
		new(StringComparer.OrdinalIgnoreCase);

	private AnimTrack? _selectedAnimation;
	private float _animationPlaybackFrame = 0.0f;
	private int _selectedTemplateIndex = 0;

	// Rayman Legends: bones have no length (0) and the bone scale is not
	// multiplied by it. Set when a Legends PBK/SKL/ANM was converted on load.
	private static bool s_legendsMode;
	private bool _legendsMode;

	private string PrepareLegends(string path, LegendsConverter.FileKind kind)
	{
		return PrepareLegends(path, kind, out _);
	}

	private string PrepareLegends(
		string path,
		LegendsConverter.FileKind kind,
		out bool converted)
	{
		string result = LegendsConverter.PrepareForRead(
			path, kind, out converted);

		if (converted)
		{
			if (!_legendsMode)
				GD.Print("Rayman Legends data detected (" +
					Path.GetFileName(path) + "): using Legends bone rules.");

			_legendsMode = true;
			s_legendsMode = true;
			s_zalAlphaDivisor = 255.0f; // Legends: ubi-canvas /255
			_fadeSpinBox?.SetValueNoSignal(s_zalAlphaDivisor);
		}

		return result;
	}

	private const float AnimationPlaybackFPS = 60.0f;

	// Playback controls. The ANM does not store a frame rate, so the speed
	// is adjustable: measure one loop in the game and set fps = Length / seconds.
	private float _playbackFps = AnimationPlaybackFPS;
	private bool _playbackPaused = false;
	private SpinBox? _fpsSpinBox;
	private CheckButton? _pauseToggle;
	private HSlider? _frameSlider;

	// ---- Preview options / caches (full-character rendering) ----
	private bool _fullCharacter = true;
	private bool _verbose = false;
	private CheckButton? _fullCharacterToggle;

	// Skeleton bone key -> index in the skeleton (and in ANM BonesLists).
	private Dictionary<uint, int>? _skeletonBoneLookup;

	// Skeleton bone tag (as string) -> index in the skeleton. Template bones
	// share Tags with the skeleton bones they represent, while their Keys
	// are per-file instance IDs.
	private Dictionary<string, int>? _skeletonTagLookup;

	// Skeleton bone index -> parent bone index (-1 for roots).
	private int[]? _skeletonParents;

	// World transforms of the skeleton for the current frame. Template root
	// bones attach to these so parts stay connected to their skeleton parent.
	private BoneTransform[]? _skeletonTransforms;

	// Origins / Jungle Run: one bone length per skeleton bone, taken from the templates active in the current
	// BML entry (bone length * SizeMultiplier), as ubi-canvas' UpdateBoneLength does. Without it the joints are
	// placed with the skeleton's rest lengths while the patches are scaled with their own pack's, so packs with
	// other bone lengths (Livingstone's death / face sets) come out stretched. Same switch as ActorPoser.
	private static bool s_useActiveBoneLengths = true;
	private Dictionary<int, float>? _boneLengthOverride;
	private SpinBox? _fadeSpinBox;

	private void ApplyActiveBoneLengths(List<(AnimPatchBank Bank, int Index, uint TemplateId)> active)
	{
		_boneLengthOverride = null;
		_skeletonTransforms = null;
		_transformCache.Clear();

		if (s_legendsMode || !s_useActiveBoneLengths || _currentSkeleton == null) return;

		var lengths = new Dictionary<int, float>();

		foreach (var item in active)
		{
			AnimTemplate template = item.Bank.Templates[item.Index];
			int count = Math.Min(template.Bones.Length, template.BonesDyn.Length);

			for (int j = 0; j < count; j++)
			{
				if (TryFindSkeletonIndex(template.Bones[j], out int skeletonIndex, out _) && !lengths.ContainsKey(skeletonIndex))
					lengths[skeletonIndex] = template.BonesDyn[j].BoneLength * template.SizeMultiplier;
			}
		}

		_boneLengthOverride = lengths;
	}

	// The camera fit is computed once per animation/template so the
	// character does not rescale every frame.
	private bool _fitValid = false;
	private Vector3 _fitCenter = Vector3.Zero;
	private float _fitScale = 1.0f;
	private Vector3 _fitMin = Vector3.Zero;
	private Vector3 _fitMax = Vector3.Zero;
	private Vector2I _fitViewportSize = Vector2I.Zero;

	// Fraction of the visible preview area the character may occupy.
	private const float FitMargin = 0.92f;

	// Layering. Patches are drawn in order of their bone Z. Ubi Z grows
	// toward the camera, so ascending = far to near. Flip this if the layers
	// come out reversed.
	private const bool ZSortAscending = true;

	// ZAL keys are treated like PAS keys: offsets added to the bone's rest Z.
	// Set to false if they turn out to be absolute values.
	private const bool ZalIsDelta = true;

	// The UV atlas overlay only depends on the bank, not the frame.
	private AnimPatchBank? _overlayBank;

	private const bool UseCurvedUvs = true;

	// When true, a template bone that shares a Tag with a skeleton bone takes
	// that skeleton bone's animated world pose directly, instead of using the
	// template's own standalone local pose (which has its own default angles,
	// e.g. pi/2, that are only meaningful outside of an animation).
	private const bool UseSkeletonPoseDirectly = true;

	// Radians added to the angle of every skeleton ROOT bone. The skeleton
	// root has no animation keys, and the animated body bone idles near -90
	// degrees, so without this the whole character renders turned 90 degrees
	// clockwise (crown on the right instead of on top). A counter-clockwise
	// quarter turn puts it upright. Set to 0 to see the unmodified result.
	private const float DebugRootAngleOffset = 1.5707964f;

	// ANM PAS keys are offsets from the bone's rest pose (angle/position are
	// added to it, scale is multiplied), not absolute local transforms.
	// When true, DebugRootAngleOffset is no longer applied. Set to false to
	// get the old "replace the rest pose" behaviour for A/B comparison.
	private const bool PasIsDelta = true;

	// Rotation keys are interpolated along the SHORTEST arc. A plain lerp
	// between e.g. +170 and -170 degrees spins the long way round for the
	// frames in between, which shows up as single-frame glitches.
	private const bool ShortestArcRotation = false;
	// (Off: MultiplierA in real tracks is ~14 rad, i.e. angles are stored
	// UNWRAPPED and the keys are only a few degrees apart, so a plain lerp is
	// the correct interpolation and shortest-arc could only do harm.)

	// ZAL alpha: parts whose bone alpha is (nearly) zero are hidden, the way
	// the game hides alternate faces/mouths/hair. Only zeros from a bone that
	// has real (non-zero) alpha keys count; an all-zero alpha column is
	// treated as unused data.
	private const bool ApplyBoneAlpha = true;

	// Below this a patch is skipped entirely (nothing visible, saves geometry).
	// Kept tiny so a fade-out reaches zero smoothly instead of popping off.
	private const float HiddenAlphaThreshold = 0.003f;

	// ZAL alpha is a DELTA on the bone's bind alpha for every layout (ubi-canvas:
	// alpha = bindAlpha + zal.alpha / divisor). runspeed.anm (Origins/Jungle Run
	// layout) only has keys of 0 or less, so the old "absolute value" rule saw
	// "no alpha track" and never faded anything.
	private const bool ZalAlphaIsDelta = true;

	// Raw ZAL alpha units per 1.0 of alpha. 255 is the Legends value. runspeed.anm's
	// raw keys only reach about -49 (log: bone 56, -49..0): at 255 that is a faint
	// pulse (alpha down to ~0.81); 100 -> 0.51; 64 -> 0.23; 50 -> ~0.02. Adjustable
	// live from the "Fade scale" box in the animation panel.
	private const float OriginsZalAlphaDivisor = 49.0f; // unverified: runspeed floor is -49, read as fully transparent
	private static float s_zalAlphaDivisor = 255.0f;

	// true: a patch's bone alpha fades the sprite smoothly (vertex alpha).
	// false: the old behaviour, a patch is either fully there or hidden.
	private const bool FadePatches = true;

	// Human-readable reasons for files that failed to load.
	private readonly List<string> _loadFailures = new();

	private readonly Dictionary<AnimTemplate,
		(Dictionary<uint, int> Lookup, BoneTransform[] Transforms)>
		_transformCache = new();

	private readonly HashSet<string> _warnedOnce = new();

	// Cached data for the bank currently displayed in the preview.
	private readonly Dictionary<uint, AnimPatchBank> _previewBanksById = new();
	private readonly Dictionary<uint, Texture2D> _previewTexturesByBankId = new();

	// ---- Skins ----
	// Atlas names are <name>_<letter><number>: the letter is the sprite sheet
	// (layout), the number is the skin variant (same layout, other pixels).
	// "rayman_a1", "rayman_a2" and "rayman_a3" share the group "rayman_a".
	private static readonly Regex SkinNameRegex = new(
		@"^(?<group>.+?_[a-z])(?<variant>\d+)$",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	// Legends names texture pages "<atlas>_<page>" (rayman_pack_basic_001_0.tga)
	// while the PBK is just "<atlas>" (rayman_pack_basic_001.pbk). Page 0 is
	// the diffuse atlas.
	private static readonly Regex TexturePageRegex = new(
		@"^(?<name>.+)_(?<page>\d+)$",
		RegexOptions.CultureInvariant);

	// File name up to the first dot: "rayman_a1_0.tga.ckd" -> "rayman_a1_0".
	private static string TextureStem(string fileName)
	{
		string name = Path.GetFileName(fileName);
		int dot = name.IndexOf('.');
		return dot > 0 ? name[..dot] : name;
	}

	// True when the texture belongs to the bank: same name (page = -1) or
	// "<bank>_<page>" (page >= 0).
	private static bool TextureNameMatchesBank(
		string textureName, string bankName, out int page)
	{
		page = -1;

		if (string.Equals(textureName, bankName, StringComparison.OrdinalIgnoreCase))
			return true;

		Match match = TexturePageRegex.Match(textureName);

		if (match.Success &&
			string.Equals(
				match.Groups["name"].Value, bankName,
				StringComparison.OrdinalIgnoreCase) &&
			int.TryParse(
				match.Groups["page"].Value,
				NumberStyles.None,
				CultureInfo.InvariantCulture,
				out page))
		{
			return true;
		}

		page = -1;
		return false;
	}

	// -1 = Auto (every bank uses its own texture). Otherwise the variant
	// number applied to every bank that has a texture with that variant.
	private int _selectedSkin = -1;
	private OptionButton? _skinSelector;

	// One entry per item after "Auto": either a texture variant number
	// (rayman_a1 -> rayman_a2) or a pack file (same bank id, other PBK).
	private readonly List<(int Variant, string? PackPath)> _skinOptions = new();

	// Legends: several PBKs can share one bank id. Full packs
	// (rayman_pack_basic_001 / rayman_pack_knight_001) are alternative skins
	// for the same slot; the skin selector switches between them.
	private string? _selectedPackPath;

	private readonly Dictionary<string, Texture2D> _textureCache =
		new(StringComparer.OrdinalIgnoreCase);

	// UV outlines are identical for every variant of a bank, cache per bank.
	private readonly Dictionary<string, List<UvAtlasView.Outline>> _outlineCache = new();

	private AnimPatchBank? _previewDisplayBank;
	private string? _previewDisplayBankPath;
	private string? _previewDisplayTexturePath;

	private struct BoneTransform
	{
		public Vector2 Position;
		public Vector2 PositionPreInvert;

		public float Angle;

		public Vector2 Scale;
		public Vector2 ScalePreLength;

		public Vector2 XAxis;
		public float XAxisLength;

		public float BoneLength;
	}

	private sealed class PatchDraw
	{
		public Texture2D Texture = null!;
		public List<Vector3> Vertices = new();
		public List<Vector2> UVs = new();
		public float Z;
		public float Alpha = 1.0f;   // 0..1 from the ZAL alpha track
	}

	private sealed class PatchSurfaceData
	{
		public Texture2D Texture { get; }
		public List<Vector3> Vertices { get; } = new();
		public List<Vector2> UVs { get; } = new();

		public PatchSurfaceData(Texture2D texture)
		{
			Texture = texture;
		}
	}

	public override void _Ready()
	{
		BuildInterface();
		LoadTemplateNames();

		GetViewport().SizeChanged += UpdateRootControlSize;

		UpdateRootControlSize();

		CallDeferred(nameof(UpdateRootControlSize));
		CallDeferred(nameof(DebugAnimationPreviewLayout));
	}

	private void OpenSceneExplorer()
	{
		SceneExplorer.ReturnScenePath = GetTree().CurrentScene?.SceneFilePath ?? "";
		GetTree().ChangeSceneToFile("res://scenes/SceneExplorer.tscn");
	}

	private void UpdateRootControlSize()
	{
		Vector2 viewportSize = GetViewport().GetVisibleRect().Size;

		if (viewportSize.X <= 0 || viewportSize.Y <= 0)
			return;

		SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopLeft);

		Position = Vector2.Zero;
		Size = viewportSize;

		GD.Print("Main Control resized to: ", Size);
	}

	private void DebugAnimationPreviewLayout()
	{
		GD.Print("========== PREVIEW LAYOUT DEBUG ==========");

		PrintControlInfo("Main", this);
		PrintControlInfo("Right Layout", _rightLayout);
		PrintControlInfo("Animation Panel", _animationPanel);
		PrintControlInfo(
			"Animation Viewport Container",
			_animationViewportContainer
		);

		GD.Print(
			"Animation Viewport",
			" | Size: ", _animationViewport.Size,
			" | Update Mode: ", _animationViewport.RenderTargetUpdateMode,
			" | Parent: ", _animationViewport.GetParent()?.Name
		);

		GD.Print("==========================================");
	}

	private void PrintControlInfo(string label, Control control)
	{
		if (control == null)
		{
			GD.Print(label, ": NULL");
			return;
		}

		GD.Print(
			label,
			" | Visible: ", control.Visible,
			" | Size: ", control.Size,
			" | Position: ", control.Position,
			" | Parent: ", control.GetParent()?.Name
		);
	}

	private void BuildInterface()
	{
		SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		ClipContents = true;

		VBoxContainer mainLayout = new VBoxContainer();
		mainLayout.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
		mainLayout.AddThemeConstantOverride("separation", 8);
		mainLayout.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		mainLayout.SizeFlagsVertical = SizeFlags.ExpandFill;
		AddChild(mainLayout);

		HBoxContainer header = new HBoxContainer();
		header.CustomMinimumSize = new Vector2(0, 40);

		Label title = new Label();
		title.Text = "UbiArt Explorer";
		title.AddThemeFontSizeOverride("font_size", 25);

		header.AddChild(title);
		mainLayout.AddChild(header);

		HBoxContainer toolbar = new HBoxContainer();

		Button addFilesButton = new Button();
		addFilesButton.Text = "Add Files";
		addFilesButton.CustomMinimumSize = new Vector2(110, 35);
		addFilesButton.Pressed += OpenFile;

		Button removeFileButton = new Button();
		removeFileButton.Text = "Remove Selected";
		removeFileButton.Pressed += RemoveSelectedFiles;

		Button clearFilesButton = new Button();
		clearFilesButton.Text = "Clear All";
		clearFilesButton.Pressed += ClearAssetList;

		Button loadAssetsButton = new Button();
		loadAssetsButton.Text = "Load Assets";
		loadAssetsButton.CustomMinimumSize = new Vector2(110, 35);
		loadAssetsButton.Pressed += LoadSelectedAssets;

		Button scenesButton = new Button();
		scenesButton.Text = "Scenes (.isc)";
		scenesButton.CustomMinimumSize = new Vector2(110, 35);
		scenesButton.Pressed += OpenSceneExplorer;

		_selectedFileLabel = new Label();
		_selectedFileLabel.Text = "0 assets selected.";
		_selectedFileLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;

		toolbar.AddChild(addFilesButton);
		toolbar.AddChild(removeFileButton);
		toolbar.AddChild(clearFilesButton);
		toolbar.AddChild(loadAssetsButton);
		toolbar.AddChild(scenesButton);
		toolbar.AddChild(_selectedFileLabel);

		mainLayout.AddChild(toolbar);

		HSplitContainer mainSplit = new HSplitContainer();
		mainSplit.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		mainSplit.SizeFlagsVertical = SizeFlags.ExpandFill;
		mainSplit.SplitOffset = 260;
		mainLayout.AddChild(mainSplit);

		PanelContainer explorerPanel = new PanelContainer();
		explorerPanel.CustomMinimumSize = new Vector2(220, 0);

		VBoxContainer explorerLayout = new VBoxContainer();

		Label explorerTitle = new Label();
		explorerTitle.Text = "SELECTED ASSETS";
		explorerTitle.AddThemeFontSizeOverride("font_size", 16);

		_fileList = new ItemList();
		_fileList.SizeFlagsVertical = SizeFlags.ExpandFill;
		_fileList.ItemSelected += OnFileItemSelected;

		explorerLayout.AddChild(explorerTitle);
		explorerLayout.AddChild(_fileList);

		explorerPanel.AddChild(explorerLayout);
		mainSplit.AddChild(explorerPanel);

		_rightLayout = new VBoxContainer();
		_rightLayout.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_rightLayout.SizeFlagsVertical = SizeFlags.ExpandFill;
		_rightLayout.AddThemeConstantOverride("separation", 8);
		mainSplit.AddChild(_rightLayout);

		HBoxContainer topRow = new HBoxContainer();
		topRow.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		topRow.SizeFlagsVertical = SizeFlags.ExpandFill;
		topRow.SizeFlagsStretchRatio = 1.5f;
		topRow.CustomMinimumSize = new Vector2(0, 180);
		topRow.AddThemeConstantOverride("separation", 8);

		// Drag the bar between the viewers and the info panels to resize.
		VSplitContainer rightSplit = new VSplitContainer();
		rightSplit.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		rightSplit.SizeFlagsVertical = SizeFlags.ExpandFill;
		_rightLayout.AddChild(rightSplit);
		rightSplit.AddChild(topRow);

		_texturePanel = new PanelContainer();
		_texturePanel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_texturePanel.SizeFlagsVertical = SizeFlags.ExpandFill;

		VBoxContainer textureLayout = new VBoxContainer();

		Label textureTitle = new Label();
		textureTitle.Text = "TEXTURE VIEWER";
		textureTitle.AddThemeFontSizeOverride("font_size", 16);

		_textureSelector = new OptionButton();
		_textureSelector.ClipText = true;
		_textureSelector.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_textureSelector.ItemSelected += OnTextureSelected;

		_textureInfo = new Label();
		_textureInfo.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		_textureInfo.Text = "No texture loaded.";

		_uvView = new UvAtlasView();

		HBoxContainer uvToolbar = new HBoxContainer();

		CheckButton outlinesToggle = new CheckButton();
		outlinesToggle.Text = "UV outlines";
		outlinesToggle.ButtonPressed = true;
		outlinesToggle.Toggled += pressed =>
		{
			_uvView.ShowOutlines = pressed;
			_uvView.QueueRedraw();
		};

		CheckButton straightToggle = new CheckButton();
		straightToggle.Text = "Straight quads";
		straightToggle.ButtonPressed = false;
		straightToggle.Toggled += pressed =>
		{
			_uvView.ShowStraightQuads = pressed;
			_uvView.QueueRedraw();
		};

		Button fitButton = new Button();
		fitButton.Text = "Fit";
		fitButton.Pressed += () => _uvView.FitToView();

		uvToolbar.AddChild(outlinesToggle);
		uvToolbar.AddChild(straightToggle);
		uvToolbar.AddChild(fitButton);

		textureLayout.AddChild(textureTitle);
		textureLayout.AddChild(_textureSelector);
		textureLayout.AddChild(_textureInfo);
		textureLayout.AddChild(uvToolbar);
		textureLayout.AddChild(_uvView);

		_texturePanel.AddChild(textureLayout);
		topRow.AddChild(_texturePanel);

		CreateAnimationPreviewPanel(topRow);

		HSplitContainer middleRow = new HSplitContainer();
		middleRow.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		middleRow.SizeFlagsVertical = SizeFlags.ExpandFill;
		middleRow.SizeFlagsStretchRatio = 1.0f;
		middleRow.CustomMinimumSize = new Vector2(0, 120);
		rightSplit.AddChild(middleRow);

		// Asset information + file properties share one scrolling column.
		ScrollContainer infoScroll = new ScrollContainer();
		infoScroll.HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled;
		infoScroll.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		infoScroll.SizeFlagsVertical = SizeFlags.ExpandFill;
		infoScroll.CustomMinimumSize = new Vector2(200, 0);

		VBoxContainer infoColumn = new VBoxContainer();
		infoColumn.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		infoColumn.AddThemeConstantOverride("separation", 8);
		infoScroll.AddChild(infoColumn);

		_previewPanel = new PanelContainer();
		_previewPanel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_previewPanel.SizeFlagsVertical = SizeFlags.ExpandFill;

		VBoxContainer previewLayout = new VBoxContainer();

		Label previewTitle = new Label();
		previewTitle.Text = "ASSET INFORMATION";
		previewTitle.AddThemeFontSizeOverride("font_size", 16);

		_previewLabel = new Label();
		_previewLabel.Text = "Add UbiArt files to get started.";
		_previewLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_previewLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;

		previewLayout.AddChild(previewTitle);
		previewLayout.AddChild(_previewLabel);

		_previewPanel.SizeFlagsVertical = SizeFlags.ShrinkBegin;
		_previewPanel.AddChild(previewLayout);
		infoColumn.AddChild(_previewPanel);
		middleRow.AddChild(infoScroll);

		_templatePanel = new PanelContainer();
		_templatePanel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_templatePanel.SizeFlagsVertical = SizeFlags.ExpandFill;

		VBoxContainer templateLayout = new VBoxContainer();

		Label templateTitle = new Label();
		templateTitle.Text = "ANIMATION TEMPLATE BROWSER";
		templateTitle.AddThemeFontSizeOverride("font_size", 16);

		HBoxContainer templateBrowser = new HBoxContainer();
		templateBrowser.SizeFlagsVertical = SizeFlags.ExpandFill;

		_templateList = new ItemList();
		_templateList.CustomMinimumSize = new Vector2(120, 0);
		_templateList.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_templateList.SizeFlagsVertical = SizeFlags.ExpandFill;
		_templateList.ItemSelected += OnTemplateSelected;

		_templateDetails = new Label();
		_templateDetails.Text =
			"Load a PBK file to browse its animation templates.";
		_templateDetails.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_templateDetails.SizeFlagsVertical = SizeFlags.ExpandFill;
		_templateDetails.VerticalAlignment = VerticalAlignment.Top;
		_templateDetails.AutowrapMode = TextServer.AutowrapMode.WordSmart;

		ScrollContainer templateDetailsScroll = new ScrollContainer();
		templateDetailsScroll.HorizontalScrollMode =
			ScrollContainer.ScrollMode.Disabled;
		templateDetailsScroll.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		templateDetailsScroll.SizeFlagsVertical = SizeFlags.ExpandFill;
		templateDetailsScroll.CustomMinimumSize = new Vector2(120, 0);
		templateDetailsScroll.AddChild(_templateDetails);

		templateBrowser.AddChild(_templateList);
		templateBrowser.AddChild(templateDetailsScroll);

		templateLayout.AddChild(templateTitle);
		templateLayout.AddChild(templateBrowser);
		AddTemplateNameControls(templateLayout);

		_templatePanel.AddChild(templateLayout);
		middleRow.AddChild(_templatePanel);

		_propertiesPanel = new PanelContainer();
		_propertiesPanel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_propertiesPanel.CustomMinimumSize = new Vector2(0, 65);

		VBoxContainer propertiesLayout = new VBoxContainer();

		Label propertiesTitle = new Label();
		propertiesTitle.Text = "FILE PROPERTIES";
		propertiesTitle.AddThemeFontSizeOverride("font_size", 16);

		GridContainer propertyGrid = new GridContainer();
		propertyGrid.Columns = 2;
		propertyGrid.SizeFlagsHorizontal = SizeFlags.ExpandFill;

		_propertyName = AddProperty(propertyGrid, "File Name:");
		_propertyExtension = AddProperty(propertyGrid, "Extension:");
		_propertyPath = AddProperty(propertyGrid, "Full Path:");

		propertiesLayout.AddChild(propertiesTitle);
		propertiesLayout.AddChild(propertyGrid);

		_propertiesPanel.AddChild(propertiesLayout);
		infoColumn.AddChild(_propertiesPanel);

		_statusLabel = new Label();
		_statusLabel.Text = "Ready. Add UbiArt files to begin.";
		_statusLabel.CustomMinimumSize = new Vector2(0, 20);
		_statusLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		mainLayout.AddChild(_statusLabel);
	}

	private void CreateAnimationPreviewPanel(Control parent)
	{
		_animationPanel = new PanelContainer();
		_animationPanel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_animationPanel.SizeFlagsVertical = SizeFlags.ExpandFill;
		_animationPanel.CustomMinimumSize = new Vector2(240, 120);

		VBoxContainer animationLayout = new VBoxContainer();
		animationLayout.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		animationLayout.SizeFlagsVertical = SizeFlags.ExpandFill;

		Label animationTitle = new Label();
		animationTitle.Text = "ANIMATION PREVIEW";
		animationTitle.AddThemeFontSizeOverride("font_size", 16);

		_animationSelector = new OptionButton();
		_animationSelector.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_animationSelector.AddItem("No animations found");
		_animationSelector.ClipText = true;
		_animationSelector.ItemSelected += OnAnimationSelected;

		_animationViewportContainer =
			GetNode<SubViewportContainer>("PreviewViewportContainer");

		_animationViewport =
			_animationViewportContainer.GetNode<SubViewport>("PreviewViewport");

		_animationPreview =
			_animationViewport.GetNode<AnimationPreview>("AnimationPreview");

		_animationViewport.Size = new Vector2I(640, 360);
		_animationViewport.RenderTargetUpdateMode =
			SubViewport.UpdateMode.Always;
		_animationViewport.OwnWorld3D = true;

		_animationViewportContainer.Stretch = true;
		_animationViewportContainer.SizeFlagsHorizontal =
			SizeFlags.ExpandFill;
		_animationViewportContainer.SizeFlagsVertical =
			SizeFlags.ExpandFill;
		_animationViewportContainer.CustomMinimumSize =
			new Vector2(0, 180);
		_animationViewportContainer.Visible = true;

		_animationPreviewStatus = new Label();
		_animationPreviewStatus.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		_animationPreviewStatus.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_animationPreviewStatus.Text =
			"Preview scene loaded. Waiting for animation data.";

		animationLayout.AddChild(animationTitle);
		animationLayout.AddChild(_animationSelector);

		_fullCharacterToggle = new CheckButton();
		_fullCharacterToggle.Text = "Full character (animation BML)";
		_fullCharacterToggle.ButtonPressed = _fullCharacter;
		_fullCharacterToggle.Toggled += OnFullCharacterToggled;
		animationLayout.AddChild(_fullCharacterToggle);

		HBoxContainer skinRow = new HBoxContainer();
		skinRow.SizeFlagsHorizontal = SizeFlags.ExpandFill;

		Label skinLabel = new Label();
		skinLabel.Text = "Skin";

		_skinSelector = new OptionButton();
		_skinSelector.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_skinSelector.AddItem("Auto");
		_skinSelector.ClipText = true;
		_skinSelector.ItemSelected += OnSkinSelected;

		skinRow.AddChild(skinLabel);
		skinRow.AddChild(_skinSelector);
		animationLayout.AddChild(skinRow);

		HBoxContainer playbackRow = new HBoxContainer();
		playbackRow.SizeFlagsHorizontal = SizeFlags.ExpandFill;

		Label fpsLabel = new Label();
		fpsLabel.Text = "Speed (frames/sec)";

		_fpsSpinBox = new SpinBox();
		_fpsSpinBox.MinValue = 1.0;
		_fpsSpinBox.MaxValue = 240.0;
		_fpsSpinBox.Step = 0.5;
		_fpsSpinBox.Value = _playbackFps;
		_fpsSpinBox.ValueChanged += OnFpsChanged;

		_pauseToggle = new CheckButton();
		_pauseToggle.Text = "Pause";
		_pauseToggle.Toggled += OnPauseToggled;

		playbackRow.AddChild(fpsLabel);
		playbackRow.AddChild(_fpsSpinBox);
		playbackRow.AddChild(_pauseToggle);
		animationLayout.AddChild(playbackRow);

		HBoxContainer fadeRow = new HBoxContainer();
		fadeRow.SizeFlagsHorizontal = SizeFlags.ExpandFill;

		Label fadeLabel = new Label();
		fadeLabel.Text = "Fade scale (raw alpha per 100%)";
		fadeLabel.TooltipText =
			"ZAL alpha is stored as a small integer delta. Lower = stronger fades. " +
			"255 is the Legends scale; try 100 / 64 / 50 and compare with the game.";

		SpinBox fadeSpinBox = new SpinBox();
		_fadeSpinBox = fadeSpinBox;
		fadeSpinBox.MinValue = 1.0;
		fadeSpinBox.MaxValue = 1000.0;
		fadeSpinBox.Step = 1.0;
		fadeSpinBox.Value = s_zalAlphaDivisor;
		fadeSpinBox.ValueChanged += OnFadeScaleChanged;

		fadeRow.AddChild(fadeLabel);
		fadeRow.AddChild(fadeSpinBox);
		animationLayout.AddChild(fadeRow);

		CheckBox activeLengthsBox = new CheckBox
		{
			Text = "Origins: use active bone lengths",
			ButtonPressed = s_useActiveBoneLengths,
			TooltipText = "Fixes stretched limbs when a pack has other bone lengths than the skeleton. Untick if parts fly apart."
		};
		activeLengthsBox.Toggled += on =>
		{
			s_useActiveBoneLengths = on;
			_transformCache.Clear();
			_skeletonTransforms = null;
			if (_playbackPaused && _selectedAnimation != null)
				BuildSelectedTemplatePreview(_selectedTemplateIndex);
		};
		animationLayout.AddChild(activeLengthsBox);

		_frameSlider = new HSlider();
		_frameSlider.MinValue = 0.0;
		_frameSlider.MaxValue = 1.0;
		_frameSlider.Step = 0.01;
		_frameSlider.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_frameSlider.ValueChanged += OnFrameSliderChanged;
		animationLayout.AddChild(_frameSlider);

		Node originalParent = _animationViewportContainer.GetParent();
		originalParent.RemoveChild(_animationViewportContainer);

		_animationViewportContainer.SetAnchorsAndOffsetsPreset(
			Control.LayoutPreset.FullRect
		);

		animationLayout.AddChild(_animationViewportContainer);
		animationLayout.AddChild(_animationPreviewStatus);

		ScrollContainer animationScroll = new ScrollContainer();
		animationScroll.HorizontalScrollMode =
			ScrollContainer.ScrollMode.Disabled;
		animationScroll.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		animationScroll.SizeFlagsVertical = SizeFlags.ExpandFill;
		animationScroll.AddChild(animationLayout);

		_animationPanel.AddChild(animationScroll);
		parent.AddChild(_animationPanel);

		GD.Print("Connected to existing AnimationPreview scene.");
	}

	private Label AddProperty(GridContainer grid, string propertyName)
	{
		Label nameLabel = new Label();
		nameLabel.Text = propertyName;

		Label valueLabel = new Label();
		valueLabel.Text = "-";
		valueLabel.AutowrapMode = TextServer.AutowrapMode.Arbitrary;
		valueLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;

		grid.AddChild(nameLabel);
		grid.AddChild(valueLabel);

		return valueLabel;
	}

	private void OpenFile()
	{
		GD.Print("Add Files button pressed.");

		bool nativeDialogSupported =
			DisplayServer.HasFeature(DisplayServer.Feature.NativeDialogFile);

		if (!nativeDialogSupported)
		{
			_statusLabel.Text = "Native file dialogs are not supported.";
			GD.PushWarning("Native file dialogs are not supported by this display server.");
			return;
		}

		string[] filters =
		{
			"*.pbk.ckd,*.pbk,*.skl.ckd,*.skl,*.anm.ckd," +
			"*.png,*.tga,*.dds,*.tga.ckd,*.dds.ckd,*.png.ckd;" +
			"All UbiArt Assets",
			"*.pbk.ckd,*.pbk,*.skl.ckd,*.skl,*.anm.ckd;UbiArt Animation Files",
			"*.png,*.tga,*.dds,*.tga.ckd,*.dds.ckd,*.png.ckd;Texture Files",
			"*.*;All Files"
		};

		int parentWindowId = GetWindow().GetWindowId();

		Error result = DisplayServer.FileDialogShow(
			"Add UbiArt Files",
			"",
			"",
			false,
			DisplayServer.FileDialogMode.OpenFiles,
			filters,
			Callable.From<bool, string[], int>(OnNativeFileSelected),
			parentWindowId
		);

		GD.Print("Native file dialog result: ", result);

		if (result != Error.Ok)
		{
			_statusLabel.Text = "Could not open native file dialog: " + result;
			GD.PushError("DisplayServer.FileDialogShow failed: " + result);
		}
		else
		{
			_statusLabel.Text = "Waiting for file selection...";
		}
	}

	private void OnNativeFileSelected(bool status, string[] selectedPaths, int selectedFilterIndex)
	{
		GD.Print("Native file dialog callback received.");

		if (!status || selectedPaths == null || selectedPaths.Length == 0)
		{
			GD.Print("File selection cancelled.");
			_statusLabel.Text = "File selection cancelled.";
			return;
		}

		int addedCount = 0;

		foreach (string path in selectedPaths)
		{
			if (AddAssetPath(path))
				addedCount++;
		}

		_selectedFileLabel.Text = _assetPaths.Count + " assets selected.";
		_statusLabel.Text = addedCount + " file(s) added. " + _assetPaths.Count + " asset(s) in the list.";

		GD.Print("Added files: ", addedCount, ". Total assets: ", _assetPaths.Count);
	}

	private bool AddAssetPath(string path)
	{
		if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
		{
			GD.PushWarning("Invalid or missing file: " + path);
			return false;
		}

		string fullPath = Path.GetFullPath(path);

		foreach (string existingPath in _assetPaths)
		{
			if (string.Equals(existingPath, fullPath, StringComparison.OrdinalIgnoreCase))
			{
				GD.Print("File already in asset list: ", fullPath);
				return false;
			}
		}

		_assetPaths.Add(fullPath);

		string fileName = Path.GetFileName(fullPath);
		_fileList.AddItem(fileName);

		int itemIndex = _fileList.ItemCount - 1;
		_fileList.SetItemTooltip(itemIndex, fullPath);

		GD.Print("Added asset: ", fullPath);
		return true;
	}

	private void RemoveSelectedFiles()
	{
		int[] selectedItems = _fileList.GetSelectedItems();

		if (selectedItems.Length == 0)
		{
			_statusLabel.Text = "Select a file in the asset list to remove it.";
			return;
		}

		Array.Sort(selectedItems);
		Array.Reverse(selectedItems);

		foreach (int index in selectedItems)
		{
			if (index < 0 || index >= _assetPaths.Count)
				continue;

			string removedPath = _assetPaths[index];
			GD.Print("Removed asset: ", removedPath);

			_assetPaths.RemoveAt(index);
			_fileList.RemoveItem(index);
		}

		_selectedFileLabel.Text = _assetPaths.Count + " assets selected.";
		_statusLabel.Text = "Removed selected file(s). " + _assetPaths.Count + " asset(s) remain.";

		UpdateSelectedFileProperties(-1);
	}

	private void ClearAssetList()
	{
		_assetPaths.Clear();
		_fileList.Clear();

		_selectedFileLabel.Text = "0 assets selected.";
		_statusLabel.Text = "Asset list cleared.";

		UpdateSelectedFileProperties(-1);
	}

	private void UpdateSelectedFileProperties(int index)
	{
		if (index < 0 || index >= _assetPaths.Count)
		{
			_propertyName.Text = "-";
			_propertyExtension.Text = "-";
			_propertyPath.Text = "-";
			return;
		}

		string path = _assetPaths[index];

		_propertyName.Text = Path.GetFileName(path);
		_propertyExtension.Text = Path.GetExtension(path);
		_propertyPath.Text = path;
	}

	private void LoadSelectedAssets()
	{
		if (_assetPaths.Count == 0)
		{
			_statusLabel.Text = "No assets selected. Add files first.";
			return;
		}

		_legendsMode = false;
		s_legendsMode = false;
		s_zalAlphaDivisor = OriginsZalAlphaDivisor; // Origins/RJR: keys bottom out at -49
		_fadeSpinBox?.SetValueNoSignal(s_zalAlphaDivisor);
		_selectedPackPath = null;
		_currentBank = null;
		_currentSkeleton = null;
		_skeletonBoneLookup = null;
		_skeletonTagLookup = null;
		_skeletonParents = null;
		_skeletonTransforms = null;
		_selectedAnimation = null;
		_fitValid = false;
		_overlayBank = null;
		_transformCache.Clear();
		_loadedBanks.Clear();
		_ownerTextureCache.Clear();
		_loadedAnimations.Clear();
		_loadedSkeletons.Clear();
		_animationSkeletonNames.Clear();
		_animationPaths.Clear();
		_loadFailures.Clear();

		_previewBanksById.Clear();
		_previewTexturesByBankId.Clear();

		_previewDisplayBank = null;
		_previewDisplayBankPath = null;
		_previewDisplayTexturePath = null;

		_animationSelector.Clear();
		_animationSelector.AddItem("No animations found");

		_templateList.Clear();
		_templateDetails.Text = "Load a PBK file to browse its animation templates.";

		ClearTextures();

		_animationPreview?.ClearPreview();
		_animationPreviewStatus.Text = "Loading animation assets...";

		_previewLabel.Text = "Loading selected assets...";
		_statusLabel.Text = "Loading " + _assetPaths.Count + " selected asset(s)...";

		int loadedCount = 0;
		int failedCount = 0;

		foreach (string path in _assetPaths)
		{
			string fileName = Path.GetFileName(path);
			GD.Print("Loading selected asset: ", path);

			try
			{
				if (fileName.EndsWith(".pbk.ckd", StringComparison.OrdinalIgnoreCase) ||
					fileName.EndsWith(".pbk", StringComparison.OrdinalIgnoreCase))
				{
					LoadMatchingTextures(path);
					ReadPbkFile(path);
					loadedCount++;
				}
				else if (fileName.EndsWith(".skl.ckd", StringComparison.OrdinalIgnoreCase) ||
					fileName.EndsWith(".skl", StringComparison.OrdinalIgnoreCase))
				{
					LoadTexturesInDirectory(path);
					ReadSklFile(path);
					loadedCount++;
				}
				else if (fileName.EndsWith(".anm.ckd", StringComparison.OrdinalIgnoreCase))
				{
					ReadAnmFile(path);
					loadedCount++;
				}
				else if (IsTextureFile(fileName))
				{
					LoadSelectedTexture(path);
					loadedCount++;
				}
				else
				{
					GD.Print("No reader connected for: ", fileName);
					failedCount++;
				}
			}
			catch (Exception exception)
			{
				failedCount++;
				GD.PushError("Failed to load " + path + "\n" + exception);
				AddLoadFailure(fileName, exception);
			}
		}

		BuildFirstLumPreview();

		if (_animationPaths.Count > 0)
			OnAnimationSelected(_animationSelector.Selected);

		_selectedFileLabel.Text = _assetPaths.Count + " assets selected.";
		_statusLabel.Text = "Asset loading finished. Loaded: " + loadedCount +
			". Unsupported/failed: " + failedCount + ".";

		_previewLabel.Text =
			"LOADED ASSET GROUP\n\n" +
			"Selected files: " + _assetPaths.Count + "\n" +
			"Successfully processed: " + loadedCount + "\n" +
			"Unsupported/failed: " + failedCount + "\n\n" +
			"Skeleton loaded: " + (_currentSkeleton != null) + "\n" +
			"Animation banks loaded: " + _loadedBanks.Count + "\n" +
			"ANM files loaded: " + _loadedAnimations.Count + "\n" +
			"Textures loaded: " + _texturePaths.Count +
			BuildFailureSummary();
	}

	private void DiscoverAnimationsInDirectory(string skeletonPath)
	{
		string? directory = Path.GetDirectoryName(skeletonPath);

		if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
			return;

		string[] animationFiles = Directory.GetFiles(
			directory,
			"*.anm.ckd"
		);

		Array.Sort(animationFiles, StringComparer.OrdinalIgnoreCase);

		GD.Print("");
		GD.Print("========== ANM DISCOVERY ==========");
		GD.Print("Directory: ", directory);
		GD.Print("Found animations: ", animationFiles.Length);

		foreach (string animationPath in animationFiles)
		{
			try
			{
				ReadAnmFile(animationPath);
			}
			catch (Exception exception)
			{
				GD.PushWarning(
					"Could not read animation: " +
					animationPath + "\n" + exception
				);
			}
		}

		GD.Print("Loaded animations: ", _loadedAnimations.Count);
		GD.Print("===================================");
	}

	private void ReadAnmFile(string path)
	{
		string fullPath = Path.GetFullPath(path);

		if (_loadedAnimations.ContainsKey(fullPath))
			return;

		AnimTrack animation;

		try
		{
			animation = ANMReader.Read(
				PrepareLegends(fullPath, LegendsConverter.FileKind.Anm));
		}
		catch (Exception exception)
		{
			AddLoadFailure(Path.GetFileName(fullPath), exception);
			throw;
		}

		_loadedAnimations.Add(fullPath, animation);

		try
		{
			string? skeletonPath = TryFindSkeletonPathInAnm(fullPath);

			if (skeletonPath != null)
			{
				_animationSkeletonNames[fullPath] =
					NormalizeSkeletonName(skeletonPath);
			}
		}
		catch (Exception exception)
		{
			GD.PushWarning(
				"Could not read the skeleton path inside " +
				Path.GetFileName(fullPath) + ": " + exception.Message);
		}
		_animationPaths.Add(fullPath);

		if (_animationPaths.Count == 1)
			_animationSelector.Clear();

		_animationSelector.AddItem(Path.GetFileName(fullPath));

		if (_animationPaths.Count == 1)
			_animationSelector.Select(0);

		GD.Print("");
		GD.Print("========== ANM DIAGNOSTICS ==========");
		GD.Print("File: ", Path.GetFileName(fullPath));
		GD.Print("Version: ", animation.Version);
		GD.Print("Length: ", animation.Length);
		GD.Print("BML tracks: ", animation.Bml.Count);
		GD.Print("BML entries: ", animation.TotalBmlEntries);
		GD.Print("PAS keyframes: ", animation.BonePAS.Count);
		GD.Print("First PAS frame: ", animation.BonePAS.Count > 0 ? animation.BonePAS[0].Frame : -1);
		GD.Print("File size: ", animation.FileLength);
		GD.Print("Parsed bytes: ", animation.ParsedBytes);
		GD.Print("Unparsed bytes: ", animation.UnparsedBytes);
		GD.Print("=====================================");

		if (_animationPaths.Count == 1)
			OnAnimationSelected(0);
	}

	private void OnAnimationSelected(long index)
	{
		int selectedIndex = (int)index;

		if (selectedIndex < 0 || selectedIndex >= _animationPaths.Count)
			return;

		string path = _animationPaths[selectedIndex];

		if (!_loadedAnimations.TryGetValue(path, out AnimTrack animation))
			return;

		_selectedAnimation = animation;

		SelectSkeletonForAnimation(path);

		// BML dump is verbose; only print it when verbose logging is on.
		if (_verbose)
		{
			foreach (AnimTrackBML track in animation.Bml)
			{
				GD.Print(
					"BML FRAME: ", track.Frame,
					" | ENTRIES: ", track.Entries.Count
				);

				foreach (AnimTrackBML.Entry entry in track.Entries)
				{
					GD.Print(
						"  BANK: 0x", entry.TextureBankId.ToString("X8"),
						" | TEMPLATE: 0x", entry.TemplateId.ToString("X8")
					);
				}
			}
		}

		_animationPlaybackFrame = 0.0f;
		_fitValid = false;

		if (_frameSlider != null)
		{
			_frameSlider.MaxValue = Mathf.Max(animation.Length, 1.0f);
			_frameSlider.SetValueNoSignal(0.0);
		}

		// Track bone indices follow the skeleton the animation was authored
		// for. A different count means the indices will not line up.
		if (_currentSkeleton != null)
		{
			GD.Print(
				"[bones] ", Path.GetFileName(path),
				": ", animation.BonesLists.Count, " bone lists | skeleton has ",
				_currentSkeleton.Bones.Length, " bones");

			if (animation.BonesLists.Count != _currentSkeleton.Bones.Length)
			{
				GD.PushWarning(
					"[bones] " + Path.GetFileName(path) + " has " +
					animation.BonesLists.Count + " bone lists but the loaded " +
					"skeleton has " + _currentSkeleton.Bones.Length +
					" bones. This animation was probably made for a " +
					"different skeleton, so its bones will be misplaced.");
			}
		}

		_animationPreviewStatus.Text =
			"ANIMATION: " + Path.GetFileName(path) + "\n" +
			"Version: " + animation.Version + "\n" +
			"Length: " + animation.Length + "\n" +
			"BML tracks: " + animation.Bml.Count + "\n" +
			"BML entries: " + animation.TotalBmlEntries + "\n" +
			"Parsed: " + animation.ParsedBytes + " / " +
			animation.FileLength + " bytes\n" +
			"Playback: Playing";

		DumpSkeletonPose();

		GD.Print(
			"Playing ANM: ",
			Path.GetFileName(path),
			" | Length: ",
			animation.Length
		);

		BuildSelectedTemplatePreview(_selectedTemplateIndex);
	}

	// One-shot diagnostic: rest pose vs animated pose vs resulting world
	// angle for every skeleton bone at the current frame.
	private void DumpSkeletonPose()
	{
		if (_currentSkeleton == null ||
			_selectedAnimation == null ||
			_skeletonParents == null)
			return;

		_skeletonTransforms = null;
		BoneTransform[] world = GetSkeletonTransforms();

		GD.Print("");
		GD.Print(
			"===== SKELETON POSE @ frame ", _animationPlaybackFrame,
			" | MultiplierP=", _selectedAnimation.MultiplierP,
			" MultiplierA=", _selectedAnimation.MultiplierA,
			" MultiplierS=", _selectedAnimation.MultiplierS,
			" | DebugRootAngleOffset=", DebugRootAngleOffset
		);

		for (int i = 0; i < _currentSkeleton.Bones.Length; i++)
		{
			AnimBoneDyn dyn = _currentSkeleton.BonesDyn[i];

			bool animated = TrySampleBone(
				_selectedAnimation,
				i,
				_animationPlaybackFrame,
				out BoneAnimationPose pose
			);

			GD.Print(
				"bone ", i,
				" tag=", _currentSkeleton.Bones[i].Tag,
				" parent=", _skeletonParents[i],
				" | rest angle=", dyn.Angle.Value,
				" pos=", dyn.Position.X, ",", dyn.Position.Y,
				" | ", animated
					? "anim angle=" + pose.Rotation +
					  " pos=" + pose.Position.X + "," + pose.Position.Y
					: "not animated",
				" | world angle=", world[i].Angle,
				" pos=", world[i].Position
			);
		}

		GD.Print("=====================================");

		_skeletonTransforms = null;
	}

	private void ClearTextures()
	{
		_texturePaths.Clear();
		_textureOriginalNames.Clear();
		_textureSelector.Clear();
		_textureCache.Clear();
		_outlineCache.Clear();
		_selectedSkin = -1;
		_selectedPackPath = null;
		RefreshSkinOptions();

		_uvView.ClearAll();

		_textureInfo.Text = "No texture loaded.";
	}

	private bool IsTextureFile(string fileName)
	{
		return fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
			fileName.EndsWith(".tga", StringComparison.OrdinalIgnoreCase) ||
			fileName.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) ||
			LegendsConverter.IsCookedTexture(fileName);
	}

	private void AddTexturePath(string path)
	{
		if (!File.Exists(path))
			return;

		// Cooked Legends textures (.tga.ckd / .dds.ckd) are shown through a
		// plain .dds copy named after the texture (rayman_a1.tga.ckd -> rayman_a1.dds).
		string fullPath = Path.GetFullPath(LegendsConverter.ResolveCookedTexture(path));

		foreach (string existingPath in _texturePaths)
		{
			if (string.Equals(existingPath, fullPath, StringComparison.OrdinalIgnoreCase))
				return;
		}

		_texturePaths.Add(fullPath);
		if (!string.Equals(Path.GetFullPath(path), fullPath, StringComparison.OrdinalIgnoreCase))
			_textureOriginalNames[fullPath] = Path.GetFileName(path);

		_textureSelector.AddItem(TextureDisplayName(fullPath));
	}

	// Cooked Legends textures are opened through a temp .dds copy; keep showing
	// the real file name (e.g. rayman_a1.tga.ckd).
	private readonly Dictionary<string, string> _textureOriginalNames =
		new(StringComparer.OrdinalIgnoreCase);

	private string TextureDisplayName(string path)
	{
		return _textureOriginalNames.TryGetValue(path, out string? name)
			? name
			: Path.GetFileName(path);
	}

	private void LoadSelectedTexture(string path)
	{
		AddTexturePath(path);

		int index = _texturePaths.FindIndex(
			p => string.Equals(p, Path.GetFullPath(LegendsConverter.ResolveCookedTexture(path)), StringComparison.OrdinalIgnoreCase)
		);

		if (index >= 0)
		{
			_textureSelector.Select(index);
			LoadTexture(index);
		}
	}

	private void LoadTexturesInDirectory(string assetPath)
	{
		string? directory = Path.GetDirectoryName(assetPath);

		if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
		{
			_textureInfo.Text = "Could not find the asset directory.";
			return;
		}

		string[] textureFiles = Directory.GetFiles(directory);
		Array.Sort(textureFiles, StringComparer.OrdinalIgnoreCase);

		foreach (string texturePath in textureFiles)
		{
			if (IsTextureFile(Path.GetFileName(texturePath)))
				AddTexturePath(texturePath);
		}

		if (_texturePaths.Count > 0)
		{
			_textureSelector.Select(0);
			LoadTexture(0);
		}
		else
		{
			_textureInfo.Text = "No PNG, TGA, or DDS textures found in this directory.";
		}
	}

	private string GetPbkBaseName(string pbkPath)
	{
		string name = Path.GetFileName(pbkPath);

		if (name.EndsWith(".ckd", StringComparison.OrdinalIgnoreCase))
			name = Path.GetFileNameWithoutExtension(name);

		if (name.EndsWith(".pbk", StringComparison.OrdinalIgnoreCase))
			name = Path.GetFileNameWithoutExtension(name);

		return name;
	}

	private void LoadMatchingTextures(string pbkPath)
	{
		string directory = Path.GetDirectoryName(pbkPath)!;
		string baseName = GetPbkBaseName(pbkPath);

		string[] possibleTextures =
		{
			baseName + ".png",
			baseName + ".tga",
			baseName + ".dds",
			baseName + ".tga.ckd",
			baseName + ".dds.ckd",
			baseName + ".png.ckd"
		};

		foreach (string textureName in possibleTextures)
		{
			string texturePath = Path.Combine(directory, textureName);

			if (File.Exists(texturePath))
				AddTexturePath(texturePath);
		}

		// Legends: texture pages named <bank>_<page> beside the PBK.
		string[] directoryFiles = Directory.GetFiles(directory);
		Array.Sort(directoryFiles, StringComparer.OrdinalIgnoreCase);

		foreach (string file in directoryFiles)
		{
			if (IsTextureFile(Path.GetFileName(file)) &&
				TextureNameMatchesBank(
					TextureStem(file), baseName, out int filePage) &&
				filePage >= 0)
			{
				AddTexturePath(file);
			}
		}

		// Alternate skins of the same atlas (rayman_a1 -> rayman_a2, a3 ...).
		if (TryParseSkinName(baseName, out string pbkGroup, out _))
		{
			string[] siblings = Directory.GetFiles(directory);
			Array.Sort(siblings, StringComparer.OrdinalIgnoreCase);

			foreach (string sibling in siblings)
			{
				if (!IsTextureFile(Path.GetFileName(sibling)))
					continue;

				if (TryParseSkinName(
						Path.GetFileNameWithoutExtension(sibling),
						out string siblingGroup, out _) &&
					string.Equals(
						siblingGroup, pbkGroup,
						StringComparison.OrdinalIgnoreCase))
				{
					AddTexturePath(sibling);
				}
			}
		}

		if (_texturePaths.Count > 0)
		{
			int matchingIndex = _texturePaths.FindIndex(
				p => TextureNameMatchesBank(
					Path.GetFileNameWithoutExtension(p), baseName, out _)
			);

			if (matchingIndex >= 0)
			{
				_textureSelector.Select(matchingIndex);
				LoadTexture(matchingIndex);
			}
		}
		else
		{
			_textureInfo.Text = "No matching texture found beside the PBK file.";
		}
	}

	private void OnTextureSelected(long index)
	{
		LoadTexture((int)index);
	}

	private void LoadTexture(int index)
	{
		if (index < 0 || index >= _texturePaths.Count)
			return;

		string path = _texturePaths[index];

		Image? loadedImage = LoadImageFile(path);
		Image image = loadedImage ?? new Image();
		Error error = loadedImage == null ? Error.Failed : Error.Ok;

		if (error != Error.Ok)
		{
			_uvView.SetTexture(null, null);

			_textureInfo.Text = "Could not load texture: " + path;
			_statusLabel.Text = "Texture loading failed.";
			return;
		}

		ImageTexture texture = ImageTexture.CreateFromImage(image);
		_uvView.SetTexture(texture, path);

		// Every texture shows the UV outlines of its own PBK (variants of an
		// atlas share the layout, so they use the same outlines).
		ShowOutlinesForTexture(path);

		_textureInfo.Text =
			TextureDisplayName(path) + "\n" +
			"Dimensions: " + image.GetWidth() + " x " + image.GetHeight();

		_statusLabel.Text = "Loaded texture: " + TextureDisplayName(path);

		_fitValid = false;

		CallDeferred(nameof(RefreshTexturePreviewLayout));
	}

	private void RefreshTexturePreviewLayout()
	{
		if (IsInstanceValid(_uvView))
			_uvView.QueueRedraw();
	}

	private void ReadPbkFile(string path)
	{
		try
		{
			string pbkReadPath = PrepareLegends(
				path, LegendsConverter.FileKind.Pbk, out bool pbkConverted);

			// Converted Legends files use the plain full-float layout, which
			// the reader must parse with the Origins settings (Jungle Run
			// stores templates in a packed form).
			AnimPatchBank bank = PbkReader.Read(pbkReadPath, pbkConverted);
			_currentBank = bank;

			_loadedBanks[Path.GetFullPath(path)] = bank;

			PopulateTemplateList(bank);

			GD.Print(
				"Successfully parsed PBK: ",
				Path.GetFileName(path),
				" | Version: ",
				bank.Version,
				" | Templates: ",
				bank.Templates.Length
			);

			// The full PBK dump is very large; only print it when verbose.
			if (_verbose)
				PrintPbkDiagnostics(bank);
		}
		catch (Exception exception)
		{
			_currentBank = null;

			_templateList.Clear();
			_templateDetails.Text = "Could not load templates.";

			GD.PushError("PBK parsing failed for " + path + "\n" + exception);
		}
	}

	private void PrintPbkDiagnostics(AnimPatchBank bank)
	{
		GD.Print("");
		GD.Print("========== PBK BANK DIAGNOSTICS ==========");

		GD.Print("Version: ", bank.Version);
		GD.Print("Bank ID: ", bank.BankId.StringID);
		GD.Print("Unknown value: ", bank.Unk);

		GD.Print("");
		GD.Print("TEMPLATE KEY/VALUE MAPPING");

		int count = Math.Min(
			bank.TemplateKeys.Keys.Length,
			bank.TemplateKeys.Values.Length
		);

		for (int i = 0; i < count; i++)
		{
			GD.Print(
				"Entry ", i,
				" | Key: 0x", bank.TemplateKeys.Keys[i].ToString("X8"),
				" | Value: ", bank.TemplateKeys.Values[i]
			);
		}

		GD.Print("ANIMATION TEMPLATES");

		for (int i = 0; i < bank.Templates.Length; i++)
		{
			AnimTemplate template = bank.Templates[i];

			GD.Print("------------------------------------------");
			GD.Print("Template Index: ", i);
			GD.Print("Size Multiplier: ", template.SizeMultiplier);

			GD.Print("Bones: ", template.Bones.Length);
			GD.Print("Dynamic Bones: ", template.BonesDyn.Length);
			GD.Print("Patch Points: ", template.PatchPoints.Length);
			GD.Print("Patches: ", template.Patches.Length);

			GD.Print(
				"Template Bone Keys: ",
				template.BoneKeys.Keys.Length
			);

			GD.Print(
				"Template Bone Values: ",
				template.BoneKeys.Values.Length
			);

			for (int b = 0; b < template.Bones.Length; b++)
			{
				AnimBone bone = template.Bones[b];

				GD.Print("  BONE ", b);
				GD.Print("    Key: ", bone.Key.StringID);
				GD.Print("    Parent: ", bone.ParentKey.StringID);
				GD.Print("    Tag: ", bone.Tag);
				GD.Print("    Point Links: ", bone.PointLinks.Length);

				if (b < template.BonesDyn.Length)
				{
					AnimBoneDyn dyn = template.BonesDyn[b];

					GD.Print(
						"    GLOBAL POSITION: ",
						dyn.GlobalPosition.X, ", ",
						dyn.GlobalPosition.Y
					);

					GD.Print(
						"    GLOBAL ANGLE: ",
						dyn.GlobalAngle
					);

					GD.Print(
						"    LOCAL POSITION: ",
						dyn.Position.X, ", ",
						dyn.Position.Y
					);

					GD.Print(
						"    LOCAL ANGLE: ",
						dyn.Angle.Value
					);

					GD.Print(
						"    SCALE: ",
						dyn.Scale.X, ", ",
						dyn.Scale.Y
					);

					GD.Print("    Z: ", dyn.Z);
					GD.Print("    ALPHA: ", dyn.Alpha);
				}
			}
		}

		GD.Print("==========================================");
		GD.Print("");
	}

	// Builds the initial preview and caches all loaded banks and textures.
	private void BuildFirstLumPreview()
	{
		if (_animationPreview == null)
		{
			_animationPreviewStatus.Text =
				"Animation preview scene is unavailable.";
			return;
		}

		if (_loadedBanks.Count == 0)
		{
			_animationPreviewStatus.Text =
				"No PBK animation bank was loaded.";
			return;
		}

		RefreshSkinOptions();
		RebuildPreviewTextures();

		if (_previewDisplayBank == null ||
			_previewDisplayBankPath == null ||
			_previewDisplayTexturePath == null ||
			_previewBanksById.Count == 0 ||
			_previewTexturesByBankId.Count == 0)
		{
			_animationPreviewStatus.Text =
				"Could not find a loaded PBK with a matching texture.";

			GD.PushWarning(
				"No loaded PBK/texture pair was found for the animation preview."
			);

			return;
		}

		if (_previewDisplayBank.Templates.Length == 0)
		{
			_animationPreviewStatus.Text =
				"The selected PBK contains no templates.";
			return;
		}

		_fitValid = false;
		_overlayBank = null;

		// The template browser and animation preview now use the same bank.
		PopulateTemplateList(_previewDisplayBank);

		int textureIndex = _texturePaths.FindIndex(
			p => string.Equals(
				p,
				_previewDisplayTexturePath,
				StringComparison.OrdinalIgnoreCase
			)
		);

		if (textureIndex >= 0)
		{
			_textureSelector.Select(textureIndex);
			LoadTexture(textureIndex);
		}

		_templateList.Select(0);

		ShowTemplateDetails(0);
		BuildSelectedTemplatePreview(0);
	}

	// Rebuilds the preview. With "Full character" on and an animation
	// selected, every template listed in the animation's active BML entry is
	// combined into one mesh. Otherwise only the selected template is shown.
	private void BuildSelectedTemplatePreview(int templateIndex)
	{
		if (_previewDisplayBank == null ||
			_previewDisplayBankPath == null ||
			_previewDisplayTexturePath == null)
		{
			_animationPreviewStatus.Text =
				"No preview bank is available.";
			return;
		}

		if (templateIndex < 0 ||
			templateIndex >= _previewDisplayBank.Templates.Length)
		{
			return;
		}

		if (_previewBanksById.Count == 0 ||
			_previewTexturesByBankId.Count == 0)
		{
			_animationPreviewStatus.Text =
				"Preview bank textures are unavailable.";
			return;
		}

		try
		{
			_transformCache.Clear();
			_skeletonTransforms = null;

			bool characterMode =
				_fullCharacter &&
				_selectedAnimation != null &&
				_selectedAnimation.Bml.Count > 0;

			Mesh mesh = characterMode
				? BuildCharacterMesh(
					_selectedAnimation!,
					_animationPlaybackFrame)
				: BuildBankMesh(
					_previewDisplayBank,
					templateIndex,
					_previewBanksById,
					_previewTexturesByBankId);

			_animationPreview.SetPreviewMesh(mesh);

			string modeText = characterMode
				? "Displaying full character | frame " +
				  _animationPlaybackFrame.ToString(
					  "F1", CultureInfo.InvariantCulture)
				: "Displaying template " + templateIndex;

			string loopText = _selectedAnimation != null && _playbackFps > 0.0f
				? " / " + _selectedAnimation.Length.ToString(
					"F0", CultureInfo.InvariantCulture) +
				  " | loop " + (_selectedAnimation.Length / _playbackFps)
					.ToString("F2", CultureInfo.InvariantCulture) +
				  " s @ " + _playbackFps.ToString(
					"F1", CultureInfo.InvariantCulture) + " fps"
				: "";

			_animationPreviewStatus.Text =
				modeText + loopText + "\n" +
				"Bank: " + Path.GetFileName(_previewDisplayBankPath) + "\n" +
				"Atlas: " + Path.GetFileName(_previewDisplayTexturePath) + "\n" +
				"Texture-backed banks: " + _previewTexturesByBankId.Count;

			Log(
				"Updated preview. Bank: ",
				Path.GetFileName(_previewDisplayBankPath),
				" | Mode: ", characterMode ? "character" : "template",
				" | Selected template: ", templateIndex
			);
		}
		catch (Exception exception)
		{
			_animationPreviewStatus.Text =
				"Could not build the preview. See Output.";

			string message =
				"Preview generation failed (template " +
				templateIndex + "):\n" + exception;

			// This runs every frame during playback: report each distinct
			// failure once instead of flooding the Output panel.
			if (_warnedOnce.Add(message))
				GD.PushError(message);
		}
	}

	// Texture for a bank. Skin selected -> that variant of the bank's group;
	// otherwise the exact name, then any texture of the same group.
	private string? FindMatchingTexture(string baseName)
	{
		bool hasSkinName = TryParseSkinName(
			baseName, out string group, out int ownVariant);

		if (_selectedSkin >= 0 && hasSkinName)
		{
			foreach (string texturePath in _texturePaths)
			{
				if (TryParseSkinName(
						Path.GetFileNameWithoutExtension(texturePath),
						out string g, out int v) &&
					v == _selectedSkin &&
					string.Equals(g, group, StringComparison.OrdinalIgnoreCase))
				{
					return texturePath;
				}
			}
		}

		foreach (string texturePath in _texturePaths)
		{
			string textureName = Path.GetFileNameWithoutExtension(texturePath);

			if (string.Equals(textureName, baseName, StringComparison.OrdinalIgnoreCase))
				return texturePath;
		}

		// Legends texture pages: <bank>_0, <bank>_1 ... (page 0 = diffuse).
		string? pageTexture = null;
		int bestPage = int.MaxValue;

		foreach (string texturePath in _texturePaths)
		{
			if (TextureNameMatchesBank(
					Path.GetFileNameWithoutExtension(texturePath),
					baseName, out int page) &&
				page >= 0 && page < bestPage)
			{
				pageTexture = texturePath;
				bestPage = page;
			}
		}

		if (pageTexture != null)
			return pageTexture;

		if (!hasSkinName)
			return null;

		string? best = null;
		int bestVariant = int.MaxValue;

		foreach (string texturePath in _texturePaths)
		{
			if (TryParseSkinName(
					Path.GetFileNameWithoutExtension(texturePath),
					out string g, out int v) &&
				string.Equals(g, group, StringComparison.OrdinalIgnoreCase) &&
				v < bestVariant)
			{
				best = texturePath;
				bestVariant = v;
			}
		}

		return best;
	}

	private static bool TryParseSkinName(
		string baseName, out string group, out int variant)
	{
		Match match = SkinNameRegex.Match(baseName);

		if (match.Success &&
			int.TryParse(
				match.Groups["variant"].Value,
				NumberStyles.None,
				CultureInfo.InvariantCulture,
				out variant))
		{
			group = match.Groups["group"].Value;
			return true;
		}

		group = baseName;
		variant = 0;
		return false;
	}

	// Godot's Image.Load() cannot open standalone .dds files (which is what
	// cooked Legends textures contain), so those go through DdsLoader.
	private static Image? LoadImageFile(string path)
	{
		if (path.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
			return DdsLoader.Load(path);

		Image image = new Image();
		return image.Load(path) == Error.Ok ? image : null;
	}

	private Texture2D? LoadCachedTexture(string path)
	{
		if (_textureCache.TryGetValue(path, out Texture2D? cached))
			return cached;

		Image? image = LoadImageFile(path);

		if (image == null)
			return null;

		ImageTexture texture = ImageTexture.CreateFromImage(image);
		_textureCache[path] = texture;
		return texture;
	}

	// rayman_pack_costume_* PBKs are NOT skins (the real skins are
	// rayman_pack_<name>_001); they are ignored so they cannot clash with the
	// skin packs that share their bank id.
	private static bool IsCostumeBankName(string baseName)
	{
		return baseName.Contains("costume", StringComparison.OrdinalIgnoreCase);
	}

	// "rayman_pack_costume_zombi_001" -> "zombi_001"; other names unchanged.
	private static string ShortBankName(string baseName)
	{
		int index = baseName.IndexOf(
			"costume_", StringComparison.OrdinalIgnoreCase);

		return index >= 0 ? baseName[(index + "costume_".Length)..] : baseName;
	}

	// Loaded skin packs (costume_* PBKs are ignored) grouped by bank id. Banks
	// that share an id are alternatives for the same slot.
	private List<List<KeyValuePair<string, AnimPatchBank>>> GetMainBankGroups()
	{
		List<List<KeyValuePair<string, AnimPatchBank>>> groups = new();
		Dictionary<uint, List<KeyValuePair<string, AnimPatchBank>>> byId = new();

		foreach (KeyValuePair<string, AnimPatchBank> entry in _loadedBanks)
		{
			if (IsCostumeBankName(GetPbkBaseName(entry.Key)))
				continue;

			uint id = entry.Value.BankId.StringID;

			if (!byId.TryGetValue(id, out var group))
			{
				group = new List<KeyValuePair<string, AnimPatchBank>>();
				byId[id] = group;
				groups.Add(group);
			}

			group.Add(entry);
		}

		foreach (var group in groups)
		{
			group.Sort((a, b) => string.Compare(
				GetPbkBaseName(a.Key), GetPbkBaseName(b.Key),
				StringComparison.OrdinalIgnoreCase));
		}

		return groups;
	}

	// Fills _previewBanksById / _previewTexturesByBankId from the loaded PBKs
	// and the textures available for the selected skin. Exactly one bank is
	// active per bank id: the bank and its texture are always registered
	// together, so a bank is never drawn with another bank's atlas.
	private void RebuildPreviewTextures()
	{
		_ownerTextureCache.Clear();
		_previewBanksById.Clear();
		_previewTexturesByBankId.Clear();
		_previewDisplayBank = null;
		_previewDisplayBankPath = null;
		_previewDisplayTexturePath = null;

		foreach (var group in GetMainBankGroups())
		{
			List<KeyValuePair<string, AnimPatchBank>> candidates = new();

			void AddCandidate(Func<KeyValuePair<string, AnimPatchBank>, bool> match)
			{
				foreach (var entry in group)
				{
					if (match(entry) && !candidates.Contains(entry))
						candidates.Add(entry);
				}
			}

			if (_selectedPackPath != null)
				AddCandidate(e => string.Equals(
					e.Key, _selectedPackPath,
					StringComparison.OrdinalIgnoreCase));

			AddCandidate(e => GetPbkBaseName(e.Key).Contains(
				"basic", StringComparison.OrdinalIgnoreCase));
			AddCandidate(_ => true);

			foreach (var entry in candidates)
			{
				if (TryRegisterPreviewBank(entry.Key, entry.Value))
					break;

				WarnOnce(
					"No texture found for bank '" +
					GetPbkBaseName(entry.Key) +
					"' (looked for the same name, its _0 page and other " +
					"skins of its atlas).");
			}
		}
	}

	private bool TryRegisterPreviewBank(string pbkPath, AnimPatchBank bank)
	{
		string baseName = GetPbkBaseName(pbkPath);
		string? matchingTexture = FindMatchingTexture(baseName);

		if (matchingTexture == null)
			return false;

		Texture2D? texture = LoadCachedTexture(matchingTexture);

		if (texture == null)
		{
			GD.PushWarning(
				"Could not load texture for bank: " + Path.GetFileName(pbkPath));
			return false;
		}

		uint bankId = bank.BankId.StringID;

		_previewBanksById[bankId] = bank;
		_previewTexturesByBankId[bankId] = texture;

		bool isPreferredLumAtlas = string.Equals(
			baseName, "lums_a1", StringComparison.OrdinalIgnoreCase);

		if (_previewDisplayBank == null || isPreferredLumAtlas)
		{
			_previewDisplayBank = bank;
			_previewDisplayBankPath = pbkPath;
			_previewDisplayTexturePath = matchingTexture;
		}

		return true;
	}

	// Lists the skin variants found next to the loaded banks.
	private void RefreshSkinOptions()
	{
		if (_skinSelector == null)
			return;

		_skinSelector.Clear();
		_skinSelector.AddItem("Auto");
		_skinOptions.Clear();

		HashSet<string> groups = new(StringComparer.OrdinalIgnoreCase);

		foreach (string pbkPath in _loadedBanks.Keys)
		{
			if (TryParseSkinName(
				GetPbkBaseName(pbkPath), out string group, out _))
			{
				groups.Add(group);
			}
		}

		SortedSet<int> variants = new();

		foreach (string texturePath in _texturePaths)
		{
			if (TryParseSkinName(
					Path.GetFileNameWithoutExtension(texturePath),
					out string group, out int variant) &&
				groups.Contains(group))
			{
				variants.Add(variant);
			}
		}

		foreach (int variant in variants)
		{
			_skinOptions.Add((variant, null));
			_skinSelector.AddItem("Skin " + variant);
		}

		// Full packs sharing one bank id (Legends: basic / knight ...).
		foreach (var group in GetMainBankGroups())
		{
			if (group.Count < 2)
				continue;

			foreach (var entry in group)
			{
				_skinOptions.Add((-1, entry.Key));
				_skinSelector.AddItem(
					"Pack: " + ShortBankName(GetPbkBaseName(entry.Key)));
			}
		}

		int selectedItem = 0;

		if (_selectedPackPath != null)
		{
			selectedItem = _skinOptions.FindIndex(o =>
				string.Equals(
					o.PackPath, _selectedPackPath,
					StringComparison.OrdinalIgnoreCase)) + 1;

			if (selectedItem <= 0)
				_selectedPackPath = null;
		}
		else if (_selectedSkin >= 0)
		{
			selectedItem = _skinOptions.FindIndex(o =>
				o.PackPath == null && o.Variant == _selectedSkin) + 1;

			if (selectedItem <= 0)
				_selectedSkin = -1;
		}

		if (selectedItem < 0)
			selectedItem = 0;

		_skinSelector.Select(selectedItem);
	}

	private void OnSkinSelected(long index)
	{
		int item = (int)index;

		_selectedSkin = -1;
		_selectedPackPath = null;

		if (item >= 1 && item - 1 < _skinOptions.Count)
		{
			var option = _skinOptions[item - 1];

			if (option.PackPath != null)
				_selectedPackPath = option.PackPath;
			else
				_selectedSkin = option.Variant;
		}

		ApplySkinChange(showTexturePath: null);
	}

	// Rebuilds the active bank/texture set and refreshes the previews.
	// showTexturePath: PBK whose atlas the texture viewer should show.
	private void ApplySkinChange(string? showTexturePath)
	{
		if (_loadedBanks.Count == 0)
			return;

		RebuildPreviewTextures();

		string? viewerTexture = _previewDisplayTexturePath;

		if (showTexturePath != null)
		{
			viewerTexture = FindMatchingTexture(
				GetPbkBaseName(showTexturePath)) ?? viewerTexture;
		}

		if (viewerTexture != null)
		{
			int textureIndex = _texturePaths.FindIndex(
				p => string.Equals(
					p, viewerTexture,
					StringComparison.OrdinalIgnoreCase));

			if (textureIndex >= 0)
			{
				_textureSelector.Select(textureIndex);
				LoadTexture(textureIndex);
			}
		}

		BuildSelectedTemplatePreview(_selectedTemplateIndex);
	}

	// The PBK a texture belongs to: same name first, then any bank of the
	// same atlas group (the skins share the layout).
	private AnimPatchBank? FindBankForTexture(string texturePath)
	{
		string textureName = Path.GetFileNameWithoutExtension(texturePath);

		foreach (KeyValuePair<string, AnimPatchBank> entry in _loadedBanks)
		{
			if (string.Equals(
				GetPbkBaseName(entry.Key), textureName,
				StringComparison.OrdinalIgnoreCase))
			{
				return entry.Value;
			}
		}

		// Legends texture page: rayman_pack_basic_001_0 -> rayman_pack_basic_001.pbk
		foreach (KeyValuePair<string, AnimPatchBank> entry in _loadedBanks)
		{
			if (TextureNameMatchesBank(
					textureName, GetPbkBaseName(entry.Key), out int page) &&
				page >= 0)
			{
				return entry.Value;
			}
		}

		if (!TryParseSkinName(textureName, out string group, out _))
			return null;

		AnimPatchBank? best = null;
		int bestVariant = int.MaxValue;

		foreach (KeyValuePair<string, AnimPatchBank> entry in _loadedBanks)
		{
			if (TryParseSkinName(
					GetPbkBaseName(entry.Key),
					out string bankGroup, out int variant) &&
				string.Equals(
					bankGroup, group, StringComparison.OrdinalIgnoreCase) &&
				variant < bestVariant)
			{
				best = entry.Value;
				bestVariant = variant;
			}
		}

		return best;
	}

	private void ShowOutlinesForTexture(string texturePath)
	{
		AnimPatchBank? bank = FindBankForTexture(texturePath);

		if (bank == null)
		{
			_uvView.SetOutlines(new List<UvAtlasView.Outline>(), texturePath);
			return;
		}

		Vector2I textureSize = GetTextureSize(texturePath);
		Vector2 uvScale = GetLegendsUvScale(textureSize.X, textureSize.Y);

		// The cache key includes the texture size: one bank can be shown
		// against pages of different sizes.
		// Banks can share a bank id (costume packs, alternative packs), so the
		// cache is keyed by the bank object, not by its id.
		string bankId =
			System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(bank)
				.ToString("X8", CultureInfo.InvariantCulture) +
			":" + textureSize.X + "x" + textureSize.Y;

		if (!_outlineCache.TryGetValue(bankId, out var outlines))
		{
			// Owners: this bank plus banks with another id (Origins patches
			// can point at another bank's atlas). Other banks with the SAME
			// id are different packs/costumes and must not leak in.
			List<AnimPatchBank> owners = new();

			foreach (AnimPatchBank candidate in _loadedBanks.Values)
			{
				if (ReferenceEquals(candidate, bank) ||
					candidate.BankId.StringID != bank.BankId.StringID)
				{
					owners.Add(candidate);
				}
			}

			outlines = BuildUvOutlines(bank, owners, uvScale);
			_outlineCache[bankId] = outlines;
		}

		_uvView.SetOutlines(outlines, texturePath);
	}

	// Legends PBK UVs are normalized to a SQUARE of the texture's longest
	// side, not to its own width and height. A 512x256 costume page stores
	// v in 0..0.5, so v must be multiplied by 2 (u by 1). Square pages
	// (2048x2048) are unaffected.
	// Origins / Jungle Run normalize both axes by the texture WIDTH (verified on 256x512 atlases: v runs to 2.0
	// while u stops at 1.0), so only v is scaled, by width / height.
	private static Vector2 GetLegendsUvScale(int width, int height)
	{
		if (width <= 0 || height <= 0)
			return Vector2.One;

		if (!s_legendsMode)
			return new Vector2(1.0f, (float)width / height);

		float longest = Mathf.Max(width, height);

		return new Vector2(longest / width, longest / height);
	}

	// A UV normal is perpendicular to the curve tangent, so stretch the
	// tangent with the UV and rebuild the normal from it.
	private static Vector2 ScaleUvNormal(Vector2 normal, Vector2 scale)
	{
		if (scale == Vector2.One)
			return normal;

		Vector2 tangent = new Vector2(-normal.Y, normal.X);
		tangent = new Vector2(tangent.X * scale.X, tangent.Y * scale.Y);

		if (tangent.LengthSquared() < 1e-12f)
			return normal;

		tangent = tangent.Normalized();
		return new Vector2(tangent.Y, -tangent.X);
	}

	// Texture size from the file header (DDS) or the image itself.
	private static Vector2I GetTextureSize(string texturePath)
	{
		try
		{
			if (texturePath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
			{
				using FileStream stream = File.OpenRead(texturePath);
				byte[] header = new byte[20];

				if (stream.Read(header, 0, 20) == 20)
				{
					int height = BitConverter.ToInt32(header, 12);
					int width = BitConverter.ToInt32(header, 16);

					if (width > 0 && height > 0)
						return new Vector2I(width, height);
				}
			}
			else
			{
				Image image = Image.LoadFromFile(texturePath);

				if (image != null && !image.IsEmpty())
					return new Vector2I(image.GetWidth(), image.GetHeight());
			}
		}
		catch (Exception)
		{
		}

		return Vector2I.Zero;
	}

	private List<UvAtlasView.Outline> BuildUvOutlines(
		AnimPatchBank targetBank,
		IEnumerable<AnimPatchBank> ownerBanks,
		Vector2 uvScale)
	{
		Color[] patchColors =
		{
			new Color(1.0f, 0.2f, 0.2f, 1.0f),
			new Color(0.2f, 1.0f, 0.3f, 1.0f),
			new Color(0.2f, 0.6f, 1.0f, 1.0f),
			new Color(1.0f, 0.8f, 0.2f, 1.0f),
			new Color(1.0f, 0.3f, 1.0f, 1.0f)
		};

		List<UvAtlasView.Outline> outlines = new();
		int patchNumber = 0;

		foreach (AnimPatchBank ownerBank in ownerBanks)
		{
			for (int ownerIndex = 0;
				ownerIndex < ownerBank.Templates.Length;
				ownerIndex++)
			{
				AnimTemplate ownerTemplate = ownerBank.Templates[ownerIndex];

				Dictionary<uint, AnimPatchPoint> pointLookup = new();

				foreach (AnimPatchPoint point in ownerTemplate.PatchPoints)
					pointLookup[point.Key.StringID] = point;

				foreach (AnimPatch patch in ownerTemplate.Patches)
				{
					if (patch.BankId.StringID != targetBank.BankId.StringID)
						continue;

					if (patch.TemplateIndex >= targetBank.Templates.Length)
						continue;

					UvAtlasView.Outline? outline =
						BuildUvOutline(patch, pointLookup, uvScale);

					if (outline == null)
						continue;

					outline.Color = patchColors[patchNumber % patchColors.Length];
					outline.OwnerBankId = ownerBank.BankId.StringID;
					outline.OwnerTemplate = ownerIndex;

					outlines.Add(outline);
					patchNumber++;
				}
			}
		}

		return outlines;
	}

	// The UV boundary of one patch, built exactly like the mesh builds its UVs:
	// edges 0-2 and 1-3 are Bezier curves (flipped for curve 1), edges 0-1 and
	// 2-3 are straight. Result is a closed outline in normalized UV space.
	private static UvAtlasView.Outline? BuildUvOutline(
		AnimPatch patch,
		Dictionary<uint, AnimPatchPoint> pointLookup,
		Vector2 uvScale)
	{
		if (patch.Points.Length != 4)
			return null;

		Vector2[] uv = new Vector2[4];
		Vector2[] normal = new Vector2[4];

		for (int i = 0; i < 4; i++)
		{
			if (!pointLookup.TryGetValue(
				patch.Points[i].StringID,
				out AnimPatchPoint? point) || point == null)
			{
				return null;
			}

			uv[i] = new Vector2(point.UV.X * uvScale.X, point.UV.Y * uvScale.Y);
			normal[i] = ScaleUvNormal(
				new Vector2(point.Normal.X, point.Normal.Y), uvScale);
		}

		Vector2[] edge0 = BuildBezierControlPoints(
			uv[0], uv[2], normal[0], normal[2], false, false);

		Vector2[] edge1 = BuildBezierControlPoints(
			uv[1], uv[3], normal[1], normal[3], true, true);

		const int samples = 16;
		List<Vector2> curve = new();

		// 0 -> 2 along the first curve.
		for (int i = 0; i <= samples; i++)
			curve.Add(EvaluateCubicBezier(i / (float)samples, edge0));

		// Straight 2 -> 3, then 3 -> 1 back along the second curve,
		// and the polyline closes with the straight 1 -> 0.
		for (int i = samples; i >= 0; i--)
			curve.Add(EvaluateCubicBezier(i / (float)samples, edge1));

		return new UvAtlasView.Outline
		{
			Curve = curve.ToArray(),
			Quad = new[] { uv[0], uv[2], uv[3], uv[1] }
		};
	}

	private Mesh BuildTemplateMesh(
		AnimPatchBank bank,
		Texture2D texture,
		int templateIndex)
	{
		if (templateIndex < 0 || templateIndex >= bank.Templates.Length)
			throw new ArgumentOutOfRangeException(nameof(templateIndex));

		AnimTemplate ownerTemplate = bank.Templates[templateIndex];

		List<Vector3> vertices = new();
		List<Vector2> uvs = new();

		int processedPatches = 0;
		int skippedPatches = 0;

		GD.Print("");
		GD.Print("========== SINGLE TEMPLATE GEOMETRY ==========");
		GD.Print("Bank ID: 0x", bank.BankId.StringID.ToString("X8"));
		GD.Print("Selected template: ", templateIndex);
		GD.Print("Patch count: ", ownerTemplate.Patches.Length);
		GD.Print(
			"Texture dimensions: ",
			texture.GetWidth(), " x ", texture.GetHeight()
		);

		for (int patchIndex = 0;
			patchIndex < ownerTemplate.Patches.Length;
			patchIndex++)
		{
			AnimPatch patch = ownerTemplate.Patches[patchIndex];

			GD.Print("------------------------------------------");
			GD.Print("Owner template: ", templateIndex);
			GD.Print("Patch index: ", patchIndex);
			GD.Print("Patch target template: ", patch.TemplateIndex);
			GD.Print("Patch point count: ", patch.Points.Length);

			if (patch.BankId.StringID != bank.BankId.StringID)
			{
				GD.PushWarning(
					"Skipping patch " + patchIndex +
					": its BankId does not match the loaded bank."
				);

				skippedPatches++;
				continue;
			}

			if (patch.TemplateIndex >= bank.Templates.Length)
			{
				GD.PushWarning(
					"Skipping patch " + patchIndex +
					": TemplateIndex " + patch.TemplateIndex +
					" is outside the loaded bank."
				);

				skippedPatches++;
				continue;
			}

			if (!AppendTemplatePatchGeometry(
				patch,
				ownerTemplate,
				templateIndex,
				texture,
				vertices,
				uvs))
			{
				skippedPatches++;
				continue;
			}

			processedPatches++;
		}

		GD.Print("------------------------------------------");
		GD.Print("Selected template: ", templateIndex);
		GD.Print("Processed patches: ", processedPatches);
		GD.Print("Skipped patches: ", skippedPatches);
		GD.Print("Generated vertices: ", vertices.Count);

		if (vertices.Count == 0)
			throw new Exception(
				"Template " + templateIndex +
				" did not generate any valid geometry."
			);

		Vector3 minimum = vertices[0];
		Vector3 maximum = vertices[0];

		foreach (Vector3 vertex in vertices)
		{
			minimum = new Vector3(
				Mathf.Min(minimum.X, vertex.X),
				Mathf.Min(minimum.Y, vertex.Y),
				Mathf.Min(minimum.Z, vertex.Z)
			);

			maximum = new Vector3(
				Mathf.Max(maximum.X, vertex.X),
				Mathf.Max(maximum.Y, vertex.Y),
				Mathf.Max(maximum.Z, vertex.Z)
			);
		}

		Vector3 center = (minimum + maximum) * 0.5f;

		float width = maximum.X - minimum.X;
		float height = maximum.Y - minimum.Y;
		float largestDimension = Mathf.Max(width, height);

		float fitScale = largestDimension > 0.0001f
			? 10.0f / largestDimension
			: 1.0f;

		ArrayMesh mesh = new ArrayMesh();
		SurfaceTool surface = new SurfaceTool();

		surface.Begin(Mesh.PrimitiveType.Triangles);

		StandardMaterial3D material = new StandardMaterial3D();
		material.AlbedoTexture = texture;
		material.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
		material.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
		material.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;

		surface.SetMaterial(material);

		for (int i = 0; i < vertices.Count; i++)
		{
			Vector3 vertex = (vertices[i] - center) * fitScale;

			surface.SetUV(uvs[i]);
			surface.AddVertex(vertex);
		}

		surface.Commit(mesh);

		GD.Print(
			"Single-template mesh generated: ",
			vertices.Count,
			" vertices | ",
			vertices.Count / 3,
			" triangles"
		);

		GD.Print(
			"Original bounds: ",
			width, " x ", height,
			" | Fit scale: ", fitScale
		);

		GD.Print("==========================================");
		GD.Print("");

		return mesh;
	}

	private void Log(params object[] what)
	{
		if (_verbose)
			GD.Print(what);
	}

	private void AddLoadFailure(string fileName, Exception exception)
	{
		string firstLine = exception.Message.Split('\n')[0].Trim();
		string entry = fileName + " -> " +
			exception.GetType().Name + ": " + firstLine;

		if (_loadFailures.Contains(entry))
			return;

		_loadFailures.Add(entry);
		GD.PushWarning("LOAD FAILURE: " + entry + "\n" + exception);
	}

	private string BuildFailureSummary()
	{
		if (_loadFailures.Count == 0)
			return "";

		return "\n\nFAILED FILES:\n" + string.Join("\n", _loadFailures);
	}

	// Per-frame code paths must not spam the Output panel.
	private void WarnOnce(string message)
	{
		if (_warnedOnce.Add(message))
			GD.PushWarning(message);
	}

	// Plain Output line, printed once per distinct message.
	private void ReportOnce(string message)
	{
		if (_warnedOnce.Add("info:" + message))
			GD.Print(message);
	}

	// Finds the skeleton bone a template bone belongs to: by Tag (name hash)
	// first, then by Key for templates whose tags the skeleton does not list.
	private bool TryFindSkeletonIndex(
		AnimBone bone,
		out int skeletonIndex,
		out bool usedKeyFallback)
	{
		skeletonIndex = -1;
		usedKeyFallback = false;

		if (_currentSkeleton == null)
			return false;

		if (_skeletonTagLookup != null &&
			_skeletonTagLookup.TryGetValue(
				bone.Tag.ToString() ?? "", out skeletonIndex))
		{
			return true;
		}

		if (_skeletonBoneLookup != null &&
			_skeletonBoneLookup.TryGetValue(
				bone.Key.StringID, out skeletonIndex))
		{
			usedKeyFallback = true;
			return true;
		}

		skeletonIndex = -1;
		return false;
	}

	// Bone transforms depend only on the template and the current frame,
	// so compute them once per template per rebuild instead of per patch.
	private (Dictionary<uint, int> Lookup, BoneTransform[] Transforms)
		GetTemplateTransforms(AnimTemplate template)
	{
		if (_transformCache.TryGetValue(template, out var cached))
			return cached;

		Dictionary<uint, int> lookup = new();

		for (int i = 0; i < template.Bones.Length; i++)
			lookup[template.Bones[i].Key.StringID] = i;

		BoneTransform[] transforms =
			CalculateBoneTransforms(template, lookup);

		var entry = (lookup, transforms);
		_transformCache[template] = entry;

		return entry;
	}

	// Z of one template bone: skeleton rest Z (or the template's own), plus the
	// animated ZAL value when the animation has one for that skeleton bone.
	private float GetTemplateBoneZ(AnimTemplate template, int boneIndex)
	{
		float z = boneIndex < template.BonesDyn.Length
			? template.BonesDyn[boneIndex].Z
			: 0.0f;

		if (_currentSkeleton != null &&
			TryFindSkeletonIndex(
				template.Bones[boneIndex],
				out int skeletonIndex,
				out _))
		{
			if (skeletonIndex < _currentSkeleton.BonesDyn.Length)
				z = _currentSkeleton.BonesDyn[skeletonIndex].Z;

			if (_selectedAnimation != null &&
				TrySampleBoneZ(
					_selectedAnimation,
					skeletonIndex,
					_animationPlaybackFrame,
					out float zal))
			{
				z = ZalIsDelta ? z + zal : zal;
			}
		}

		return z;
	}

	// Samples a bone's ZAL track (indexed in skeleton order like PAS).
	private static bool TrySampleBoneZ(
		AnimTrack animation,
		int trackIndex,
		float currentFrame,
		out float z)
	{
		z = 0.0f;

		if (trackIndex < 0 || trackIndex >= animation.BonesLists.Count)
			return false;

		AnimTrackBonesList list = animation.BonesLists[trackIndex];

		int start = list.StartZAL;
		int amount = list.AmountZAL;

		if (amount == 0 || start >= animation.BoneZAL.Count)
			return false;

		amount = Math.Min(amount, animation.BoneZAL.Count - start);

		int keyIndex = 0;

		for (int i = 0; i < amount; i++)
		{
			if (animation.BoneZAL[start + i].Frame <= currentFrame)
				keyIndex = i;
			else
				break;
		}

		AnimTrackBoneZAL key = animation.BoneZAL[start + keyIndex];
		z = key.Z;

		if (keyIndex < amount - 1)
		{
			AnimTrackBoneZAL next = animation.BoneZAL[start + keyIndex + 1];

			if (next.Frame > key.Frame && currentFrame > key.Frame)
			{
				float t = (currentFrame - key.Frame) /
					(next.Frame - key.Frame);

				z = Mathf.Lerp(key.Z, next.Z, Mathf.Clamp(t, 0.0f, 1.0f));
			}
		}

		return true;
	}

	// Samples a bone's ZAL alpha (0..1). Returns false when the bone has no
	// meaningful alpha track (no keys, or every key is zero).
	private static bool TrySampleBoneAlpha(
		AnimTrack animation,
		int trackIndex,
		float currentFrame,
		out float alpha,
		float bindAlpha = 1.0f)
	{
		alpha = 1.0f;

		if (trackIndex < 0 || trackIndex >= animation.BonesLists.Count)
			return false;

		AnimTrackBonesList list = animation.BonesLists[trackIndex];

		int start = list.StartZAL;
		int amount = list.AmountZAL;

		// Rayman Legends: ZAL alpha is a DELTA on the skeleton's bind alpha
		// (ubi-canvas: alpha = bindAlpha + zal.alpha / 255). Keys are 0
		// (visible) or negative (e.g. -255 = hidden), never positive, so the
		// "all keys zero = unused" rule below would show every alternate part.
		if (s_legendsMode || ZalAlphaIsDelta)
		{
			float local = 0.0f;

			if (amount > 0 && start < animation.BoneZAL.Count)
			{
				amount = Math.Min(amount, animation.BoneZAL.Count - start);

				int legendsKey = 0;

				for (int i = 0; i < amount; i++)
				{
					if (animation.BoneZAL[start + i].Frame <= currentFrame)
						legendsKey = i;
					else
						break;
				}

				AnimTrackBoneZAL a = animation.BoneZAL[start + legendsKey];
				local = a.Alpha / s_zalAlphaDivisor;

				if (legendsKey < amount - 1)
				{
					AnimTrackBoneZAL b = animation.BoneZAL[start + legendsKey + 1];

					if (b.Frame > a.Frame && currentFrame > a.Frame)
					{
						float t = (currentFrame - a.Frame) /
							(float)(b.Frame - a.Frame);

						local = Mathf.Lerp(
							local,
							b.Alpha / s_zalAlphaDivisor,
							Mathf.Clamp(t, 0.0f, 1.0f));
					}
				}
			}

			alpha = Mathf.Clamp(bindAlpha + local, 0.0f, 1.0f);
			return true;
		}

		if (amount == 0 || start >= animation.BoneZAL.Count)
			return false;

		amount = Math.Min(amount, animation.BoneZAL.Count - start);

		bool anyVisible = false;

		for (int i = 0; i < amount; i++)
		{
			if (animation.BoneZAL[start + i].AlphaValue > 0.001f)
			{
				anyVisible = true;
				break;
			}
		}

		if (!anyVisible)
			return false;

		int keyIndex = 0;

		for (int i = 0; i < amount; i++)
		{
			if (animation.BoneZAL[start + i].Frame <= currentFrame)
				keyIndex = i;
			else
				break;
		}

		AnimTrackBoneZAL key = animation.BoneZAL[start + keyIndex];
		alpha = key.AlphaValue;

		if (keyIndex < amount - 1)
		{
			AnimTrackBoneZAL next = animation.BoneZAL[start + keyIndex + 1];

			if (next.Frame > key.Frame && currentFrame > key.Frame)
			{
				float t = (currentFrame - key.Frame) /
					(next.Frame - key.Frame);

				alpha = Mathf.Lerp(
					key.AlphaValue,
					next.AlphaValue,
					Mathf.Clamp(t, 0.0f, 1.0f));
			}
		}

		return true;
	}

	// One log line per bone that actually fades, with its raw ZAL range, so the
	// divisor can be judged from real data.
	private void DescribeFade(AnimTrack animation, int trackIndex, float bindAlpha)
	{
		if (trackIndex < 0 || trackIndex >= animation.BonesLists.Count)
			return;

		AnimTrackBonesList list = animation.BonesLists[trackIndex];
		int amount = Math.Min(list.AmountZAL, animation.BoneZAL.Count - list.StartZAL);

		if (amount <= 0)
			return;

		int min = int.MaxValue, max = int.MinValue;

		for (int i = 0; i < amount; i++)
		{
			int raw = animation.BoneZAL[list.StartZAL + i].Alpha;
			min = Math.Min(min, raw);
			max = Math.Max(max, raw);
		}

		ReportOnce(
			"[fade] bone " + trackIndex + ": bind alpha " + bindAlpha.ToString("F2") +
			", raw ZAL alpha " + min + ".." + max + " over " + amount +
			" keys, divisor " + s_zalAlphaDivisor + " -> alpha range " +
			Mathf.Clamp(bindAlpha + min / s_zalAlphaDivisor, 0f, 1f).ToString("F2") + ".." +
			Mathf.Clamp(bindAlpha + max / s_zalAlphaDivisor, 0f, 1f).ToString("F2"));
	}

	// A patch is visible if ANY of its bones is visible.
	private float ComputePatchAlpha(
		AnimPatch patch,
		AnimTemplate template,
		Dictionary<uint, int> boneLookup,
		Dictionary<uint, AnimPatchPoint> pointByKey)
	{
		if (!ApplyBoneAlpha ||
			_selectedAnimation == null ||
			_currentSkeleton == null)
		{
			return 1.0f;
		}

		float best = 0.0f;
		bool anyBone = false;

		foreach (UbiLink link in patch.Points)
		{
			if (!pointByKey.TryGetValue(link.StringID, out AnimPatchPoint? point))
				continue;

			if (!boneLookup.TryGetValue(
				point.Local.BoneId.StringID, out int boneIndex))
				continue;

			if (boneIndex < 0 || boneIndex >= template.Bones.Length)
				continue;

			float alpha = 1.0f;

			if (TryFindSkeletonIndex(
				template.Bones[boneIndex],
				out int skeletonIndex,
				out _))
			{
				float bindAlpha =
					skeletonIndex >= 0 &&
					skeletonIndex < _currentSkeleton.BonesDyn.Length
						? _currentSkeleton.BonesDyn[skeletonIndex].Alpha
						: 1.0f;

				// Origins/Jungle Run skeletons may not carry a usable bind alpha (0).
				// The keys can only lower alpha, so a 0 bind would hide the bone forever.
				if (!s_legendsMode && bindAlpha <= 0.0001f)
					bindAlpha = 1.0f;

				if (!TrySampleBoneAlpha(
					_selectedAnimation,
					skeletonIndex,
					_animationPlaybackFrame,
					out alpha,
					bindAlpha))
				{
					alpha = 1.0f;
				}
				else if (alpha < 0.999f)
				{
					DescribeFade(_selectedAnimation, skeletonIndex, bindAlpha);
				}
			}

			anyBone = true;
			best = Mathf.Max(best, alpha);
		}

		return anyBone ? best : 1.0f;
	}

	private float ComputePatchZ(
		AnimPatch patch,
		AnimTemplate template,
		Dictionary<uint, int> boneLookup,
		Dictionary<uint, AnimPatchPoint> pointByKey)
	{
		float sum = 0.0f;
		int count = 0;

		foreach (UbiLink link in patch.Points)
		{
			if (!pointByKey.TryGetValue(link.StringID, out AnimPatchPoint? point))
				continue;

			if (!boneLookup.TryGetValue(
				point.Local.BoneId.StringID, out int boneIndex))
				continue;

			if (boneIndex < 0 || boneIndex >= template.Bones.Length)
				continue;

			sum += GetTemplateBoneZ(template, boneIndex);
			count++;
		}

		return count > 0 ? sum / count : 0.0f;
	}

	// Texture of one specific loaded PBK (by file name), cached. Used for patches that name their own pack.
	private readonly Dictionary<AnimPatchBank, Texture2D?> _ownerTextureCache = new();

	private bool TryGetOwnerBankTexture(AnimPatchBank bank, out Texture2D texture)
	{
		if (!_ownerTextureCache.TryGetValue(bank, out Texture2D? cached))
		{
			cached = null;

			foreach (KeyValuePair<string, AnimPatchBank> entry in _loadedBanks)
			{
				if (!ReferenceEquals(entry.Value, bank)) continue;

				string? file = FindMatchingTexture(GetPbkBaseName(entry.Key));
				if (file != null) cached = LoadCachedTexture(file);
				break;
			}

			_ownerTextureCache[bank] = cached;
		}

		texture = cached!;
		return cached != null;
	}

	// Appends every patch of one template as an individually sortable draw.
	// Returns how many patches produced geometry.
	private int CollectTemplateSurfaces(
		AnimPatchBank ownerBank,
		int ownerTemplateIndex,
		Dictionary<uint, AnimPatchBank> banksById,
		Dictionary<uint, Texture2D> texturesByBankId,
		List<PatchDraw> draws)
	{
		if (ownerTemplateIndex < 0 ||
			ownerTemplateIndex >= ownerBank.Templates.Length)
		{
			throw new ArgumentOutOfRangeException(nameof(ownerTemplateIndex));
		}

		AnimTemplate ownerTemplate = ownerBank.Templates[ownerTemplateIndex];

		(Dictionary<uint, int> boneLookup, _) =
			GetTemplateTransforms(ownerTemplate);

		Dictionary<uint, AnimPatchPoint> pointByKey = new();

		foreach (AnimPatchPoint point in ownerTemplate.PatchPoints)
			pointByKey[point.Key.StringID] = point;

		int processedPatches = 0;

		for (int patchIndex = 0;
			patchIndex < ownerTemplate.Patches.Length;
			patchIndex++)
		{
			AnimPatch patch = ownerTemplate.Patches[patchIndex];

			try
			{
			uint targetBankId = patch.BankId.StringID;

			// Origins / Jungle Run: every skin pack of an actor (a1, c1, f1, f2...) carries the SAME header
			// bank id, so a lookup by id alone returns whichever pack was registered, and the patch gets the
			// wrong atlas and template table. A patch that names its own pack's id belongs to the owner bank.
			AnimPatchBank? targetBankOrNull = null;
			Texture2D? targetTextureOrNull = null;

			if (ownerBank.BankId.StringID == targetBankId &&
				TryGetOwnerBankTexture(ownerBank, out Texture2D ownerTexture))
			{
				targetBankOrNull = ownerBank;
				targetTextureOrNull = ownerTexture;
			}

			if (targetBankOrNull == null && !banksById.TryGetValue(targetBankId, out targetBankOrNull))
			{
				WarnOnce(
					"Skipping patch " + patchIndex +
					": target bank 0x" + targetBankId.ToString("X8") +
					" was not loaded."
				);

				continue;
			}

			AnimPatchBank targetBank = targetBankOrNull!;

			if (targetTextureOrNull == null && !texturesByBankId.TryGetValue(targetBankId, out targetTextureOrNull))
			{
				WarnOnce(
					"Skipping patch " + patchIndex +
					": no texture was loaded for target bank 0x" +
					targetBankId.ToString("X8")
				);

				continue;
			}

			Texture2D targetTexture = targetTextureOrNull!;

			if (patch.TemplateIndex >= targetBank.Templates.Length)
			{
				WarnOnce(
					"Skipping patch " + patchIndex +
					": target template index " + patch.TemplateIndex +
					" is outside target bank 0x" +
					targetBankId.ToString("X8")
				);

				continue;
			}

			// Fully hidden by the animation's alpha track (alternate faces etc.).
			// Anything in between is a fade and is drawn with that alpha.
			float patchAlpha = ComputePatchAlpha(
				patch, ownerTemplate, boneLookup, pointByKey);

			if (patchAlpha < HiddenAlphaThreshold)
				continue;

			if (patchAlpha < 0.999f)
			{
				ReportOnce(
					"[fade] template " + ownerTemplateIndex + " patch " +
					patchIndex + " has a fading alpha track.");
			}

			PatchDraw draw = new PatchDraw
			{
				Texture = targetTexture,
				Alpha = FadePatches ? patchAlpha : 1.0f
			};

			bool generated = AppendTemplatePatchGeometry(
				patch,
				ownerTemplate,
				ownerTemplateIndex,
				targetTexture,
				draw.Vertices,
				draw.UVs
			);

			if (!generated)
				continue;

			// Never let one bad frame (NaN / absurd coordinates) poison the
			// mesh or the fit bounds.
			bool finiteGeometry = true;

			foreach (Vector3 vertex in draw.Vertices)
			{
				if (!float.IsFinite(vertex.X) ||
					!float.IsFinite(vertex.Y) ||
					Mathf.Abs(vertex.X) > 100000.0f ||
					Mathf.Abs(vertex.Y) > 100000.0f)
				{
					finiteGeometry = false;
					break;
				}
			}

			if (!finiteGeometry)
			{
				WarnOnce(
					"Skipped patch " + patchIndex + " of template " +
					ownerTemplateIndex +
					": it produced non-finite coordinates on some frame."
				);

				continue;
			}

			draw.Z = ComputePatchZ(
				patch, ownerTemplate, boneLookup, pointByKey);

			draws.Add(draw);
			processedPatches++;
			}
			catch (Exception patchException)
			{
				// One bad patch (e.g. a point on a bone of another template)
				// must not stop the whole character from building.
				WarnOnce(
					"Skipped patch " + patchIndex + " of template " +
					ownerTemplateIndex + ": " + patchException.Message);
			}
		}

		Log(
			"Template ", ownerTemplateIndex,
			": ", processedPatches, "/", ownerTemplate.Patches.Length,
			" patches generated geometry."
		);

		return processedPatches;
	}

	// Union of the character's bounds over the whole animation, so the fit
	// holds for every frame instead of only the first one.
	private void ComputeAnimationBounds(
		AnimTrack track,
		out Vector3 minimum,
		out Vector3 maximum)
	{
		minimum = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
		maximum = new Vector3(float.MinValue, float.MinValue, float.MinValue);

		float savedFrame = _animationPlaybackFrame;
		float step = Mathf.Max(1.0f, Mathf.Ceil(track.Length / 120.0f));

		for (float frame = 0.0f;
			frame < Mathf.Max(track.Length, 1.0f);
			frame += step)
		{
			_animationPlaybackFrame = frame;
			_transformCache.Clear();
			_skeletonTransforms = null;

			try
			{
				List<PatchDraw> draws =
					CollectCharacterDraws(track, frame, out _);

				ExpandBounds(draws, ref minimum, ref maximum);
			}
			catch (Exception exception)
			{
				WarnOnce("Fit sampling failed: " + exception.Message);
			}
		}

		_animationPlaybackFrame = savedFrame;
		_transformCache.Clear();
		_skeletonTransforms = null;
	}

	private static void ExpandBounds(
		List<PatchDraw> draws,
		ref Vector3 minimum,
		ref Vector3 maximum)
	{
		foreach (PatchDraw draw in draws)
		{
			foreach (Vector3 vertex in draw.Vertices)
			{
				minimum = new Vector3(
					Mathf.Min(minimum.X, vertex.X),
					Mathf.Min(minimum.Y, vertex.Y),
					Mathf.Min(minimum.Z, vertex.Z)
				);

				maximum = new Vector3(
					Mathf.Max(maximum.X, vertex.X),
					Mathf.Max(maximum.Y, vertex.Y),
					Mathf.Max(maximum.Z, vertex.Z)
				);
			}
		}
	}

	// Uniform scale (aspect ratio is never changed) that makes the bounds fit
	// inside what the preview camera can actually see.
	private float ComputeFitScale(Vector3 minimum, Vector3 maximum)
	{
		float width = Mathf.Max(maximum.X - minimum.X, 0.0001f);
		float height = Mathf.Max(maximum.Y - minimum.Y, 0.0001f);

		float fallback = 10.0f / Mathf.Max(width, height);

		Vector2 viewSize = new Vector2(
			_animationViewport.Size.X,
			_animationViewport.Size.Y
		);

		Camera3D? camera = _animationViewport.GetCamera3D();

		if (camera == null || viewSize.X <= 0.0f || viewSize.Y <= 0.0f)
			return fallback;

		float aspect = viewSize.X / viewSize.Y;
		float visibleWidth;
		float visibleHeight;

		if (camera.Projection == Camera3D.ProjectionType.Orthogonal)
		{
			if (camera.KeepAspect == Camera3D.KeepAspectEnum.Height)
			{
				visibleHeight = camera.Size;
				visibleWidth = visibleHeight * aspect;
			}
			else
			{
				visibleWidth = camera.Size;
				visibleHeight = visibleWidth / aspect;
			}
		}
		else
		{
			Vector3 origin =
				((Node)_animationPreview as Node3D)?.GlobalPosition ??
				Vector3.Zero;

			Vector3 forward = -camera.GlobalTransform.Basis.Z;
			float distance = (origin - camera.GlobalPosition).Dot(forward);

			if (distance <= 0.01f)
				return fallback;

			float extent =
				2.0f * distance * Mathf.Tan(Mathf.DegToRad(camera.Fov) * 0.5f);

			if (camera.KeepAspect == Camera3D.KeepAspectEnum.Height)
			{
				visibleHeight = extent;
				visibleWidth = extent * aspect;
			}
			else
			{
				visibleWidth = extent;
				visibleHeight = extent / aspect;
			}
		}

		return Mathf.Min(
			visibleWidth * FitMargin / width,
			visibleHeight * FitMargin / height
		);
	}

	private void UpdateFit(List<PatchDraw> draws, AnimTrack? fitTrack)
	{
		Vector2I viewportSize = _animationViewport.Size;

		if (!_fitValid)
		{
			Vector3 minimum = new Vector3(
				float.MaxValue, float.MaxValue, float.MaxValue);
			Vector3 maximum = new Vector3(
				float.MinValue, float.MinValue, float.MinValue);

			if (fitTrack != null)
				ComputeAnimationBounds(fitTrack, out minimum, out maximum);

			if (minimum.X > maximum.X)
				ExpandBounds(draws, ref minimum, ref maximum);

			_fitMin = minimum;
			_fitMax = maximum;
			_fitCenter = (minimum + maximum) * 0.5f;
			_fitScale = ComputeFitScale(minimum, maximum);
			_fitViewportSize = viewportSize;
			_fitValid = true;

			Log(
				"Preview fit: bounds ", maximum - minimum,
				" | scale ", _fitScale
			);
		}
		else if (viewportSize != _fitViewportSize)
		{
			// The panel was resized: same bounds, new visible area.
			_fitScale = ComputeFitScale(_fitMin, _fitMax);
			_fitViewportSize = viewportSize;
		}
	}

	// Turns the collected draws into one ArrayMesh. Patches are ordered by
	// Z; consecutive patches on the same atlas share a surface, and each
	// surface gets an increasing render priority so Godot keeps that order.
	private Mesh CommitSurfaces(
		List<PatchDraw> draws,
		string description,
		AnimTrack? fitTrack)
	{
		int totalVertices = 0;

		foreach (PatchDraw draw in draws)
			totalVertices += draw.Vertices.Count;

		if (totalVertices == 0)
		{
			// Empty templates exist (e.g. teensy_a1 template 40 has no bones
			// and no patches). Show nothing instead of failing the preview.
			WarnOnce(description + " has no geometry to draw.");
			return new ArrayMesh();
		}

		UpdateFit(draws, fitTrack);

		Vector3 center = _fitCenter;
		float fitScale = _fitScale;

		// OrderBy is stable, so equal-Z patches keep BML / patch order.
		List<PatchDraw> ordered = ZSortAscending
			? draws.OrderBy(d => d.Z).ToList()
			: draws.OrderByDescending(d => d.Z).ToList();

		ArrayMesh mesh = new ArrayMesh();

		int surfaceCount = 0;
		int index = 0;

		while (index < ordered.Count)
		{
			Texture2D texture = ordered[index].Texture;

			SurfaceTool surface = new SurfaceTool();
			surface.Begin(Mesh.PrimitiveType.Triangles);

			StandardMaterial3D material = new StandardMaterial3D();
			material.AlbedoTexture = texture;
			material.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
			material.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
			material.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
			material.VertexColorUseAsAlbedo = true;   // per-patch fade comes in as vertex alpha
			material.RenderPriority = Mathf.Clamp(surfaceCount - 128, -128, 127);

			surface.SetMaterial(material);

			while (index < ordered.Count &&
				ReferenceEquals(ordered[index].Texture, texture))
			{
				PatchDraw draw = ordered[index];

				Color tint = new Color(1f, 1f, 1f, draw.Alpha);

				for (int i = 0; i < draw.Vertices.Count; i++)
				{
					surface.SetColor(tint);
					surface.SetUV(draw.UVs[i]);
					surface.AddVertex((draw.Vertices[i] - center) * fitScale);
				}

				index++;
			}

			surface.Commit(mesh);
			surfaceCount++;
		}

		Log(
			description, ": ", totalVertices, " vertices | ",
			totalVertices / 3, " triangles | ",
			surfaceCount, " ordered surface(s) | Z range ",
			ordered[0].Z, " .. ", ordered[ordered.Count - 1].Z
		);

		return mesh;
	}

	// One template on its own (debug / "isolate part" view).
	private Mesh BuildBankMesh(
		AnimPatchBank ownerBank,
		int ownerTemplateIndex,
		Dictionary<uint, AnimPatchBank> banksById,
		Dictionary<uint, Texture2D> texturesByBankId)
	{
		List<PatchDraw> draws = new();

		_boneLengthOverride = null;
		_skeletonTransforms = null;
		_transformCache.Clear();

		CollectTemplateSurfaces(
			ownerBank,
			ownerTemplateIndex,
			banksById,
			texturesByBankId,
			draws
		);

		return CommitSurfaces(draws, "Template " + ownerTemplateIndex, null);
	}

	private Mesh BuildCharacterMesh(AnimTrack track, float frame)
	{
		List<PatchDraw> draws =
			CollectCharacterDraws(track, frame, out string description);

		return CommitSurfaces(draws, description, track);
	}

	// PBK for an atlas name from an ANM: same file name first, then another
	// skin of the same atlas group (e.g. rayman_a2 -> rayman_a1.pbk).
	private AnimPatchBank? FindBankForTextureName(string textureBaseName)
	{
		foreach (KeyValuePair<string, AnimPatchBank> loaded in _loadedBanks)
		{
			if (string.Equals(
				GetPbkBaseName(loaded.Key), textureBaseName,
				StringComparison.OrdinalIgnoreCase))
			{
				return loaded.Value;
			}
		}

		// Legends texture page: <bank>_<page> -> <bank>.pbk
		foreach (KeyValuePair<string, AnimPatchBank> loaded in _loadedBanks)
		{
			if (TextureNameMatchesBank(
					TextureStem(textureBaseName),
					GetPbkBaseName(loaded.Key), out int page) &&
				page >= 0)
			{
				return loaded.Value;
			}
		}

		if (!TryParseSkinName(textureBaseName, out string group, out _))
			return null;

		AnimPatchBank? best = null;
		int bestVariant = int.MaxValue;

		foreach (KeyValuePair<string, AnimPatchBank> loaded in _loadedBanks)
		{
			if (TryParseSkinName(
					GetPbkBaseName(loaded.Key),
					out string bankGroup, out int variant) &&
				string.Equals(
					bankGroup, group, StringComparison.OrdinalIgnoreCase) &&
				variant < bestVariant)
			{
				best = loaded.Value;
				bestVariant = variant;
			}
		}

		if (best != null)
		{
			ReportOnce(
				"[skins] '" + textureBaseName + "' has no PBK of its own; " +
				"using the layout of its atlas group.");
		}

		return best;
	}

	// First active bank (the selected pack comes first) that owns a template
	// with this key.
	private AnimPatchBank? FindBankByTemplateKey(uint templateKey)
	{
		foreach (AnimPatchBank candidate in _previewBanksById.Values)
		{
			if (Array.IndexOf(candidate.TemplateKeys.Keys, templateKey) >= 0)
				return candidate;
		}

		return null;
	}

	// The full character: every (bank, template) pair in the animation's
	// active BML entry is built with the current pose and merged into one mesh.
	private List<PatchDraw> CollectCharacterDraws(
		AnimTrack track,
		float frame,
		out string description)
	{
		AnimTrackBML? active = null;
		AnimTrackBML? earliest = null;

		foreach (AnimTrackBML bml in track.Bml)
		{
			if (earliest == null || bml.Frame < earliest.Frame)
				earliest = bml;

			if (bml.Frame <= frame &&
				(active == null || bml.Frame >= active.Frame))
			{
				active = bml;
			}
		}

		active ??= earliest;

		if (active == null)
			throw new Exception("The animation has no BML entries.");

		List<PatchDraw> surfaces = new();
		HashSet<(AnimPatchBank Bank, int Template)> drawnTemplates = new();
		var resolved = new List<(AnimPatchBank Bank, int Index, uint TemplateId)>();
		int builtParts = 0;

		Log("");
		Log("========== FULL CHARACTER BUILD ==========");
		Log("Animation frame: ", frame);
		Log("Active BML frame: ", active.Frame);
		Log("BML entries: ", active.Entries.Count);

		foreach (AnimTrackBML.Entry entry in active.Entries)
		{
			Log(
				"Resolving BML entry | Bank: 0x",
				entry.TextureBankId.ToString("X8"),
				" | Template: 0x",
				entry.TemplateId.ToString("X8")
			);

			AnimPatchBank? bank = null;

			// First try the normal PBK bank ID lookup.
			_previewBanksById.TryGetValue(
				entry.TextureBankId,
				out bank
			);

			// Origins fallback: the BML ID is a texture-path key,
			// not the PBK's actual bank ID.
			if (bank == null)
			{
				int originIndex =
					track.TexturePathKeysOrigins.IndexOf(
						entry.TextureBankId
					);

				bool mappingMissing =
					originIndex < 0 ||
					originIndex >= track.TexturePathsOrigins.Count;

				if (mappingMissing)
				{
					// Only one PBK loaded: it can only be that one.
					if (_loadedBanks.Count == 1)
					{
						bank = _loadedBanks.Values.First();

						ReportOnce(
							"[banks] texture key 0x" +
							entry.TextureBankId.ToString("X8") +
							" is not in the ANM mapping; using the only " +
							"loaded PBK.");
					}
					else
					{
						// Legends: the BML bank id is not a PBK header id and
						// not a texture-path key, so find the bank by the
						// template key instead.
						bank = FindBankByTemplateKey(entry.TemplateId);

						if (bank == null)
						{
							WarnOnce(
								"Could not resolve texture key 0x" +
								entry.TextureBankId.ToString("X8") +
								" and no loaded PBK has template 0x" +
								entry.TemplateId.ToString("X8") + "."
							);

							continue;
						}

						ReportOnce(
							"[banks] BML bank 0x" +
							entry.TextureBankId.ToString("X8") +
							" is not a loaded bank id; resolving templates " +
							"by key.");
					}
				}

				if (bank == null)
				{
					AnimTrackTexturePath originTexture =
						track.TexturePathsOrigins[originIndex];

					string textureBaseName =
						Path.GetFileNameWithoutExtension(
							originTexture.Path.Replace('\\', '/')
						);

					Log(
						"Origins texture mapping: ",
						originTexture.Path,
						" | Texture ID: 0x",
						originTexture.StringId.ToString("X8")
					);

					bank = FindBankForTextureName(textureBaseName);

					if (bank == null)
					{
						WarnOnce(
							"Origins texture '" + textureBaseName +
							"' has no matching loaded PBK."
						);

						continue;
					}

					Log(
						"Origins PBK resolved: 0x",
						bank.BankId.StringID.ToString("X8"),
						" | ",
						textureBaseName
					);
				}
			}

			// Ubi-canvas resolves the template key directly to its
			// position in the template array.
			int templateIndex = Array.IndexOf(
				bank.TemplateKeys.Keys,
				entry.TemplateId
			);

			if (templateIndex < 0)
			{
				AnimPatchBank? byKey = FindBankByTemplateKey(entry.TemplateId);

				if (byKey != null)
				{
					bank = byKey;
					templateIndex = Array.IndexOf(
						bank.TemplateKeys.Keys, entry.TemplateId);
				}
			}

			if (templateIndex < 0 ||
				templateIndex >= bank.Templates.Length)
			{
				WarnOnce(
					"BML template 0x" +
					entry.TemplateId.ToString("X8") +
					" was not found in PBK bank 0x" +
					bank.BankId.StringID.ToString("X8") +
					". Key index: " + templateIndex +
					" | Template count: " + bank.Templates.Length
				);

				continue;
			}

			// The same part can be listed twice in one BML entry.
			if (!drawnTemplates.Add((bank, templateIndex)))
				continue;

			resolved.Add((bank, templateIndex, entry.TemplateId));
		}

		// bone lengths depend on which templates are active, so they are settled before anything is posed
		ApplyActiveBoneLengths(resolved);

		foreach (var item in resolved)
		{
			AnimPatchBank bank = item.Bank;
			int templateIndex = item.Index;

			Log(
				"Resolved template index: ", templateIndex,
				" | PBK bank: 0x",
				bank.BankId.StringID.ToString("X8"),
				" | Patches: ", bank.Templates[templateIndex].Patches.Length
			);

			int generatedPatches = 0;

			try
			{
				generatedPatches = CollectTemplateSurfaces(
					bank,
					templateIndex,
					_previewBanksById,
					_previewTexturesByBankId,
					surfaces
				);
			}
			catch (Exception templateException)
			{
				// Drop only this part; keep building the rest.
				WarnOnce(
					"Skipped template " + templateIndex + " (0x" +
					item.TemplateId.ToString("X8") + "): " +
					templateException.Message);
			}

			if (generatedPatches > 0)
				builtParts++;
		}

		Log(
			"Character parts built: ",
			builtParts, "/", active.Entries.Count
		);

		Log("==========================================");

		description =
			"Character at frame " + frame +
			" (" + active.Entries.Count + " BML entries)";

		return surfaces;
	}

	private bool AppendTemplatePatchGeometry(
		AnimPatch patch,
		AnimTemplate ownerTemplate,
		int ownerTemplateIndex,
		Texture2D texture,
		List<Vector3> vertices,
		List<Vector2> uvs)
	{
		Log("");
		Log("========== PATCH TOPOLOGY DIAGNOSTICS ==========");
		Log("Owner template: ", ownerTemplateIndex);
		Log(
			"Target bank texture: ",
			texture.GetWidth(), " x ", texture.GetHeight()
		);
		Log(
			"Patch Bank ID: 0x",
			patch.BankId.StringID.ToString("X8")
		);
		Log("Patch Template Index: ", patch.TemplateIndex);
		Log("Serialized NumPoints: ", patch.NumPoints);
		Log("Actual Points.Length: ", patch.Points.Length);
		Log(
			"Owner template PatchPoints.Length: ",
			ownerTemplate.PatchPoints.Length
		);

		if (patch.NumPoints != patch.Points.Length)
		{
			WarnOnce(
				"PATCH POINT COUNT MISMATCH: NumPoints=" +
				patch.NumPoints +
				", Points.Length=" + patch.Points.Length +
				", owner template=" + ownerTemplateIndex
			);
		}

		if (patch.Points.Length != 4)
		{
			WarnOnce(
				"Skipping patch owned by template " +
				ownerTemplateIndex +
				" with " + patch.Points.Length +
				" points. The current mesh builder expects quads."
			);

			return false;
		}

		if (ownerTemplate.PatchPoints.Length == 0)
		{
			WarnOnce(
				"Skipping patch owned by template " +
				ownerTemplateIndex +
				": owner template has no patch points."
			);

			return false;
		}

		Dictionary<uint, AnimPatchPoint> pointLookup = new();
		Dictionary<uint, int> pointArrayPositions = new();

		for (int i = 0; i < ownerTemplate.PatchPoints.Length; i++)
		{
			AnimPatchPoint point = ownerTemplate.PatchPoints[i];
			uint key = point.Key.StringID;

			if (pointLookup.ContainsKey(key))
			{
				WarnOnce(
					"Duplicate patch point key found: 0x" +
					key.ToString("X8") +
					" at PatchPoints array position " + i
				);
			}

			pointLookup[key] = point;
			pointArrayPositions[key] = i;
		}

		(Dictionary<uint, int> boneLookup, BoneTransform[] transforms) =
			GetTemplateTransforms(ownerTemplate);

		List<Vector3> quadVertices = new();
		List<Vector2> quadUvs = new();
		List<Vector2> geometryNormals = new();
		List<bool> pointFlips = new();

		Vector2 minimumUv = new Vector2(
			float.MaxValue,
			float.MaxValue
		);

		Vector2 maximumUv = new Vector2(
			float.MinValue,
			float.MinValue
		);

		HashSet<uint> encounteredPointKeys = new();
		HashSet<int> encounteredPointIndices = new();

		List<string> indexSequence = new();

		bool allReferencesResolved = true;
		bool duplicateReferences = false;
		bool duplicateIndices = false;

		Log("");
		Log("PATCH POINT REFERENCE ORDER");
		Log("------------------------------------------");

		for (int referenceOrder = 0;
			referenceOrder < patch.Points.Length;
			referenceOrder++)
		{
			UbiLink pointReference = patch.Points[referenceOrder];
			uint pointKey = pointReference.StringID;

			Log("");
			Log("Reference order: ", referenceOrder);
			Log("Referenced key: 0x", pointKey.ToString("X8"));

			if (!pointLookup.TryGetValue(
				pointKey,
				out AnimPatchPoint point))
			{
				WarnOnce(
					"UNRESOLVED POINT REFERENCE: 0x" +
					pointKey.ToString("X8") +
					" | Owner template: " + ownerTemplateIndex +
					" | Reference order: " + referenceOrder
				);

				allReferencesResolved = false;
				continue;
			}

			int arrayPosition = pointArrayPositions[pointKey];

			bool repeatedKey = !encounteredPointKeys.Add(pointKey);
			bool repeatedIndex = !encounteredPointIndices.Add(
				Convert.ToInt32(point.Index)
			);

			if (repeatedKey)
			{
				duplicateReferences = true;

				WarnOnce(
					"Duplicate point reference: 0x" +
					pointKey.ToString("X8")
				);
			}

			if (repeatedIndex)
			{
				duplicateIndices = true;

				WarnOnce(
					"Duplicate point Index value: " + point.Index
				);
			}

			string indexText = Convert.ToString(
				point.Index,
				CultureInfo.InvariantCulture
			) ?? "null";

			indexSequence.Add(indexText);

			Vector2 position = GetWorldPointPosition(
				point,
				ownerTemplate,
				boneLookup,
				transforms
			);

			Vector2 uvScale = GetLegendsUvScale(
				texture.GetWidth(), texture.GetHeight());

			Vector2 uv = new Vector2(
				point.UV.X * uvScale.X,
				point.UV.Y * uvScale.Y
			);

			Vector2 localPosition = new Vector2(
				point.Local.Position.X,
				point.Local.Position.Y
			);

			Vector2 pointNormal = new Vector2(
				point.Normal.X,
				point.Normal.Y
			);

			Vector2 localNormal = new Vector2(
				point.Local.Normal.X,
				point.Local.Normal.Y
			);

			uint boneKey = point.Local.BoneId.StringID;

			Vector2 pixelUv = new Vector2(
				uv.X * texture.GetWidth(),
				uv.Y * texture.GetHeight()
			);

			minimumUv = new Vector2(
				Mathf.Min(minimumUv.X, uv.X),
				Mathf.Min(minimumUv.Y, uv.Y)
			);

			maximumUv = new Vector2(
				Mathf.Max(maximumUv.X, uv.X),
				Mathf.Max(maximumUv.Y, uv.Y)
			);

			bool normalizedUv =
				uv.X >= 0.0f && uv.X <= 1.0f &&
				uv.Y >= 0.0f && uv.Y <= 1.0f;

			Log("PatchPoints array position: ", arrayPosition);
			Log("Point.Index: ", point.Index);
			Log(
				"Point key: 0x",
				point.Key.StringID.ToString("X8")
			);

			Log("UV: ", uv);
			Log("UV pixels: ", pixelUv);
			Log("Normalized UV: ", normalizedUv);

			Log("Point normal: ", pointNormal);
			Log("Local normal: ", localNormal);

			Log("Bone key: 0x", boneKey.ToString("X8"));
			Log("Local position: ", localPosition);
			Log("World position: ", position);

			bool isFlipped = false;
			Vector2 worldNormal = localNormal;

			if (boneKey != 0 &&
				boneLookup.TryGetValue(boneKey, out int normalBoneIndex) &&
				normalBoneIndex >= 0 &&
				normalBoneIndex < transforms.Length)
			{
				BoneTransform normalBone = transforms[normalBoneIndex];

				isFlipped =
					normalBone.ScalePreLength.X *
					normalBone.ScalePreLength.Y < 0.0f;

				Vector2 direction = normalBone.XAxis;

				Vector2 perpendicular = direction.Rotated(
					Mathf.Pi * 0.5f
				);

				if (isFlipped)
					perpendicular = -perpendicular;

				Vector2 normalX = direction * localNormal.X;
				Vector2 normalY = perpendicular * localNormal.Y;

				worldNormal = (normalX + normalY).Normalized();
			}

			geometryNormals.Add(worldNormal);
			pointFlips.Add(isFlipped);

			quadVertices.Add(
				new Vector3(position.X, position.Y, 0)
			);

			quadUvs.Add(uv);
		}

		Log("");
		Log("========== PATCH SUMMARY ==========");
		Log(
			"Index sequence: [",
			string.Join(", ", indexSequence),
			"]"
		);
		Log("All references resolved: ", allReferencesResolved);
		Log("Duplicate references: ", duplicateReferences);
		Log("Duplicate Index values: ", duplicateIndices);
		Log("UV bounds: min=", minimumUv, " | max=", maximumUv);
		Log("====================================");

		if (!allReferencesResolved)
		{
			WarnOnce(
				"Skipping patch because one or more point references failed."
			);

			return false;
		}

		if (quadVertices.Count != patch.Points.Length)
		{
			WarnOnce(
				"Patch vertex count does not match reference count."
			);

			return false;
		}

		const int horizontalSubdivisions = 6;
		const int verticalSubdivisions = 6;

		Vector2[][] positionCurves = new Vector2[2][];
		Vector2[][] uvCurves = new Vector2[2][];

		int[,] curveEndpoints =
		{
			{ 0, 2 },
			{ 1, 3 }
		};

		for (int curve = 0; curve < 2; curve++)
		{
			int start = curveEndpoints[curve, 0];
			int end = curveEndpoints[curve, 1];

			bool positionFlip = curve == 0;
			bool uvFlip = curve == 1;

			positionCurves[curve] = BuildBezierControlPoints(
				new Vector2(
					quadVertices[start].X,
					quadVertices[start].Y
				),
				new Vector2(
					quadVertices[end].X,
					quadVertices[end].Y
				),
				geometryNormals[start],
				geometryNormals[end],
				pointFlips[start] ^ positionFlip,
				pointFlips[end] ^ positionFlip
			);

			AnimPatchPoint startPoint =
				ownerTemplate.PatchPoints[
					pointArrayPositions[patch.Points[start].StringID]
				];

			AnimPatchPoint endPoint =
				ownerTemplate.PatchPoints[
					pointArrayPositions[patch.Points[end].StringID]
				];

			Vector2 patchUvScale = GetLegendsUvScale(
				texture.GetWidth(), texture.GetHeight());

			Vector2 startUvNormal = ScaleUvNormal(
				new Vector2(startPoint.Normal.X, startPoint.Normal.Y),
				patchUvScale);

			Vector2 endUvNormal = ScaleUvNormal(
				new Vector2(endPoint.Normal.X, endPoint.Normal.Y),
				patchUvScale);

			uvCurves[curve] = BuildBezierControlPoints(
				quadUvs[start],
				quadUvs[end],
				startUvNormal,
				endUvNormal,
				uvFlip,
				uvFlip
			);
		}

		Vector3[,] sampledPositions =
			new Vector3[
				verticalSubdivisions + 1,
				horizontalSubdivisions + 1
			];

		Vector2[,] sampledUvs =
			new Vector2[
				verticalSubdivisions + 1,
				horizontalSubdivisions + 1
			];

		for (int y = 0; y <= verticalSubdivisions; y++)
		{
			float v = (float)y / verticalSubdivisions;

			for (int x = 0; x <= horizontalSubdivisions; x++)
			{
				float u = (float)x / horizontalSubdivisions;

				Vector2[] positionControls = new Vector2[4];
				Vector2[] uvControls = new Vector2[4];

				for (int control = 0; control < 4; control++)
				{
					positionControls[control] =
						positionCurves[0][control].Lerp(
							positionCurves[1][control],
							v
						);

					uvControls[control] =
						uvCurves[0][control].Lerp(
							uvCurves[1][control],
							v
						);
				}

				Vector2 position = EvaluateCubicBezier(
					u,
					positionControls
				);

				Vector2 uv = UseCurvedUvs
					? EvaluateCubicBezier(u, uvControls)
					: quadUvs[0].Lerp(quadUvs[2], u)
						.Lerp(quadUvs[1].Lerp(quadUvs[3], u), v);

				sampledPositions[y, x] =
					new Vector3(position.X, position.Y, 0);

				sampledUvs[y, x] = uv;
			}
		}

		for (int y = 0; y < verticalSubdivisions; y++)
		{
			for (int x = 0; x < horizontalSubdivisions; x++)
			{
				Vector3 p0 = sampledPositions[y, x];
				Vector3 p1 = sampledPositions[y, x + 1];
				Vector3 p2 = sampledPositions[y + 1, x];
				Vector3 p3 = sampledPositions[y + 1, x + 1];

				Vector2 uv0 = sampledUvs[y, x];
				Vector2 uv1 = sampledUvs[y, x + 1];
				Vector2 uv2 = sampledUvs[y + 1, x];
				Vector2 uv3 = sampledUvs[y + 1, x + 1];

				AddTriangle(
					vertices, uvs,
					p0, uv0,
					p2, uv2,
					p1, uv1
				);

				AddTriangle(
					vertices, uvs,
					p1, uv1,
					p2, uv2,
					p3, uv3
				);
			}
		}

		Log(
			"Generated Bézier patch: ",
			(horizontalSubdivisions + 1) *
			(verticalSubdivisions + 1),
			" sampled vertices | ",
			horizontalSubdivisions *
			verticalSubdivisions * 2,
			" triangles"
		);

		return true;
	}

	private static Vector2[] BuildBezierControlPoints(
		Vector2 point0,
		Vector2 point1,
		Vector2 normal0,
		Vector2 normal1,
		bool flip0 = false,
		bool flip1 = false)
	{
		float normalDistance = point0.DistanceTo(point1) * 0.5f;

		Vector2 perpendicular0 = new Vector2(
			-normal0.Y,
			normal0.X
		);

		Vector2 perpendicular1 = new Vector2(
			-normal1.Y,
			normal1.X
		);

		return new Vector2[]
		{
			point0,

			point0 + perpendicular0 *
				normalDistance * (flip0 ? -1.0f : 1.0f),

			point1 - perpendicular1 *
				normalDistance * (flip1 ? -1.0f : 1.0f),

			point1
		};
	}

	private static Vector2 EvaluateCubicBezier(
		float t,
		Vector2[] controls)
	{
		float inverse = 1.0f - t;

		float inverseSquared = inverse * inverse;
		float tSquared = t * t;

		return
			controls[0] * (inverseSquared * inverse) +
			controls[1] * (3.0f * inverseSquared * t) +
			controls[2] * (3.0f * inverse * tSquared) +
			controls[3] * (tSquared * t);
	}

	private static void AddTriangle(
		List<Vector3> vertices,
		List<Vector2> uvs,
		Vector3 a, Vector2 uvA,
		Vector3 b, Vector2 uvB,
		Vector3 c, Vector2 uvC)
	{
		vertices.Add(a);
		vertices.Add(b);
		vertices.Add(c);

		uvs.Add(uvA);
		uvs.Add(uvB);
		uvs.Add(uvC);
	}

	private struct BoneAnimationPose
	{
		public bool HasAnimation;
		public Vector2 Position;
		public float Rotation;
		public Vector2 Scale;
	}

	// Samples one bone track (indexed in SKELETON order, which is how the
	// ANM BonesLists are laid out). Returns false if the bone has no keys.
	private const float TeleportMaxFrameSpan = 1.0f;
	private const float TeleportAngleThreshold = 0.6f;     // radians
	private const float TeleportPositionThreshold = 0.5f;  // world units

	private bool TrySampleBone(
		AnimTrack animation,
		int trackIndex,
		float currentFrame,
		out BoneAnimationPose pose)
	{
		pose = default;

		if (trackIndex < 0 || trackIndex >= animation.BonesLists.Count)
			return false;

		AnimTrackBonesList boneList = animation.BonesLists[trackIndex];

		int start = boneList.StartPAS;
		int amount = boneList.AmountPAS;

		if (amount == 0 || start >= animation.BonePAS.Count)
			return false;

		amount = Math.Min(
			amount,
			animation.BonePAS.Count - start
		);

		// Pick the key by FRAME VALUE, not by list position: the key with the
		// greatest Frame <= currentFrame (the later one wins on equal frames,
		// which is how a snap/teleport is authored). The old interval scan
		// fell through to the LAST key whenever the list was not strictly
		// ascending, which made parts pop to a far-away pose.
		int keyIndex = -1;
		int earliestIndex = start;

		for (int p = 0; p < amount; p++)
		{
			ushort frameOfKey = animation.BonePAS[start + p].Frame;

			if (frameOfKey < animation.BonePAS[earliestIndex].Frame)
				earliestIndex = start + p;

			if (frameOfKey <= currentFrame &&
				(keyIndex < 0 ||
				 frameOfKey >= animation.BonePAS[keyIndex].Frame))
			{
				keyIndex = start + p;
			}
		}

		// Before the first keyframe: hold the first key.
		if (keyIndex < 0)
			keyIndex = earliestIndex;

		AnimTrackBonePAS key = animation.BonePAS[keyIndex];

		// Next key: the smallest Frame greater than the current key's.
		AnimTrackBonePAS? next = null;

		for (int p = 0; p < amount; p++)
		{
			AnimTrackBonePAS candidate = animation.BonePAS[start + p];

			if (candidate.Frame > key.Frame &&
				(next == null || candidate.Frame < next.Frame))
			{
				next = candidate;
			}
		}

		Vector2 position = new Vector2(key.PositionX, key.PositionY);
		float rotation = key.Rotation;
		bool rotationIsRadians = false;
		Vector2 scale = new Vector2(key.ScaleXValue, key.ScaleYValue);

		// A segment of one frame (or less) with a big jump is a snap/teleport
		// authored as two adjacent keys. Lerping it sweeps the part across
		// the screen (or spins it) on fractional frames, so hold the key.
		bool isTeleport = false;

		if (next != null && next.Frame - key.Frame <= TeleportMaxFrameSpan)
		{
			float angleJump = Mathf.Abs(
				(next.Rotation - key.Rotation) * animation.MultiplierA);
			float positionJump = new Vector2(
				next.PositionX - key.PositionX,
				next.PositionY - key.PositionY).Length() * animation.MultiplierP;

			isTeleport =
				angleJump > TeleportAngleThreshold ||
				positionJump > TeleportPositionThreshold;
		}

		if (next != null && currentFrame > key.Frame && !isTeleport)
		{
			float denominator = next.Frame - key.Frame;

			if (denominator > 0)
			{
				float lerp = Mathf.Clamp(
					(currentFrame - key.Frame) / denominator, 0.0f, 1.0f);

				position = position.Lerp(
					new Vector2(next.PositionX, next.PositionY), lerp);

				if (ShortestArcRotation)
				{
					float fromAngle = rotation * animation.MultiplierA;
					float toAngle = next.Rotation * animation.MultiplierA;

					float difference = Mathf.PosMod(
						toAngle - fromAngle + Mathf.Pi,
						Mathf.Tau
					) - Mathf.Pi;

					rotation = fromAngle + difference * lerp;
					rotationIsRadians = true;
				}
				else
				{
					rotation = Mathf.Lerp(rotation, next.Rotation, lerp);
				}

				scale = scale.Lerp(
					new Vector2(next.ScaleXValue, next.ScaleYValue), lerp);
			}
		}

		position *= animation.MultiplierP;

		if (!rotationIsRadians)
			rotation *= animation.MultiplierA;

		scale *= animation.MultiplierS;

		pose = new BoneAnimationPose
		{
			HasAnimation = true,
			Position = position,
			Rotation = rotation,
			Scale = scale
		};

		return true;
	}

	private BoneAnimationPose[] SampleAnimationPose(
		AnimTrack animation,
		AnimTemplate template,
		float currentFrame)
	{
		BoneAnimationPose[] poses =
			new BoneAnimationPose[template.Bones.Length];

		int boneCount = Math.Min(
			template.Bones.Length,
			template.BonesDyn.Length
		);

		for (int boneIndex = 0; boneIndex < boneCount; boneIndex++)
		{
			AnimBone bone = template.Bones[boneIndex];

			// ANM BonesLists follow the SKELETON's bone order. Template bone
			// Keys are per-file instance IDs, so match by Tag first and fall
			// back to the Key.
			int trackIndex = -1;

			if (_skeletonTagLookup != null &&
				_skeletonTagLookup.TryGetValue(
					bone.Tag.ToString() ?? "", out int tagIndex))
			{
				trackIndex = tagIndex;
			}
			else if (_skeletonBoneLookup != null &&
				_skeletonBoneLookup.TryGetValue(
					bone.Key.StringID, out int keyIndex))
			{
				trackIndex = keyIndex;
			}

			if (trackIndex < 0)
				continue;

			if (TrySampleBone(animation, trackIndex, currentFrame, out BoneAnimationPose pose))
				poses[boneIndex] = pose;
		}

		return poses;
	}

	// Builds one world transform from its (already computed) parent and
	// its local pose. Shared by template bones and skeleton bones.
	private static BoneTransform BuildBoneTransform(
		BoneTransform? parent,
		Vector2 localPosition,
		float localAngle,
		Vector2 localScale,
		float boneLength)
	{
		Vector2 positionPreInvert;
		float globalAngle;

		if (parent is BoneTransform p)
		{
			Vector2 localPositionWithParentLength =
				localPosition + new Vector2(p.BoneLength, 0);

			Vector2 scaledLocalPosition = new Vector2(
				localPositionWithParentLength.X * p.ScalePreLength.X,
				localPositionWithParentLength.Y * p.ScalePreLength.Y
			);

			Vector2 rotatedLocalPosition =
				scaledLocalPosition.Rotated(-p.Angle);

			positionPreInvert =
				p.PositionPreInvert + rotatedLocalPosition;

			globalAngle = p.Angle + localAngle;
		}
		else
		{
			positionPreInvert = localPosition;
			globalAngle = localAngle;
		}

		Vector2 scalePreLength = localScale;

		Vector2 globalScale = new Vector2(
			scalePreLength.X * (s_legendsMode ? 1.0f : boneLength),
			scalePreLength.Y
		);

		Vector2 xAxis = Vector2.Right
			.Rotated(-globalAngle) * globalScale.X;

		xAxis.Y = -xAxis.Y;

		Vector2 position = new Vector2(
			positionPreInvert.X,
			-positionPreInvert.Y
		);

		return new BoneTransform
		{
			Position = position,
			PositionPreInvert = positionPreInvert,
			Angle = globalAngle,
			Scale = globalScale,
			ScalePreLength = scalePreLength,
			XAxis = xAxis,
			XAxisLength = Mathf.Abs(globalScale.X),
			BoneLength = boneLength
		};
	}

	// World transforms of the whole skeleton at the current frame. Template
	// root bones attach to the skeleton parent of their matching bone.
	private BoneTransform[] GetSkeletonTransforms()
	{
		if (_skeletonTransforms != null)
			return _skeletonTransforms;

		AnimSkeleton skeleton = _currentSkeleton!;
		int count = skeleton.Bones.Length;

		BoneTransform[] results = new BoneTransform[count];
		bool[] done = new bool[count];
		bool[] visiting = new bool[count];

		void Calculate(int i)
		{
			if (done[i])
				return;

			if (visiting[i])
				throw new Exception(
					"A circular skeleton bone-parent relationship was found."
				);

			visiting[i] = true;

			int parentIndex = _skeletonParents![i];

			if (parentIndex >= 0)
				Calculate(parentIndex);

			AnimBoneDyn dyn = skeleton.BonesDyn[i];

			Vector2 pos = new Vector2(dyn.Position.X, dyn.Position.Y);
			float angle = dyn.Angle.Value;
			Vector2 scale = new Vector2(dyn.Scale.X, dyn.Scale.Y);

			if (_selectedAnimation != null &&
				TrySampleBone(
					_selectedAnimation,
					i,
					_animationPlaybackFrame,
					out BoneAnimationPose pose))
			{
				if (PasIsDelta)
				{
					pos += pose.Position;
					angle += pose.Rotation;
					scale = new Vector2(
						scale.X * pose.Scale.X,
						scale.Y * pose.Scale.Y
					);
				}
				else
				{
					pos = pose.Position;
					angle = pose.Rotation;
					scale = pose.Scale;
				}
			}

			if (!PasIsDelta && parentIndex < 0)
				angle += DebugRootAngleOffset;

			results[i] = BuildBoneTransform(
				parentIndex >= 0 ? results[parentIndex] : (BoneTransform?)null,
				pos,
				angle,
				scale,
				_boneLengthOverride != null && _boneLengthOverride.TryGetValue(i, out float activeLength)
					? activeLength
					: dyn.BoneLength
			);

			visiting[i] = false;
			done[i] = true;
		}

		for (int i = 0; i < count; i++)
			Calculate(i);

		_skeletonTransforms = results;
		return results;
	}

	private bool TryGetSkeletonBoneTransform(
		AnimBone bone,
		out BoneTransform result)
	{
		result = default;

		if (!TryFindSkeletonIndex(
			bone, out int skeletonIndex, out bool usedKeyFallback))
		{
			return false;
		}

		if (usedKeyFallback)
		{
			ReportOnce(
				"[bones] tag " + bone.Tag +
				" is not in the skeleton; matched by key " +
				bone.Key.StringID.ToString("X8") + " instead.");
		}

		BoneTransform[] skeletonTransforms = GetSkeletonTransforms();

		if (skeletonIndex < 0 || skeletonIndex >= skeletonTransforms.Length)
			return false;

		result = skeletonTransforms[skeletonIndex];
		return true;
	}

	// Takes position/angle/flip from the animated skeleton bone, but keeps the
	// template's own bone length (it carries the template's SizeMultiplier,
	// which the patch geometry is authored against).
	private static BoneTransform BuildBoneTransformFromSkeleton(
		BoneTransform skeletonBone,
		float boneLength)
	{
		Vector2 scalePreLength = skeletonBone.ScalePreLength;

		Vector2 globalScale = new Vector2(
			scalePreLength.X * (s_legendsMode ? 1.0f : boneLength),
			scalePreLength.Y
		);

		Vector2 xAxis = Vector2.Right
			.Rotated(-skeletonBone.Angle) * globalScale.X;

		xAxis.Y = -xAxis.Y;

		return new BoneTransform
		{
			Position = skeletonBone.Position,
			PositionPreInvert = skeletonBone.PositionPreInvert,
			Angle = skeletonBone.Angle,
			Scale = globalScale,
			ScalePreLength = scalePreLength,
			XAxis = xAxis,
			XAxisLength = Mathf.Abs(globalScale.X),
			BoneLength = boneLength
		};
	}

	private BoneTransform[] CalculateBoneTransforms(
		AnimTemplate template,
		Dictionary<uint, int> boneLookup)
	{
		int count = template.Bones.Length;

		if (template.BonesDyn.Length != count)
		{
			GD.PushWarning(
				"Bone count mismatch: " + count +
				" bones, but " + template.BonesDyn.Length +
				" dynamic bones."
			);
		}

		BoneAnimationPose[] animationPose =
			_selectedAnimation != null
				? SampleAnimationPose(
					_selectedAnimation,
					template,
					_animationPlaybackFrame
				)
				: Array.Empty<BoneAnimationPose>();

		BoneTransform[] results = new BoneTransform[count];
		bool[] calculated = new bool[count];
		bool[] calculating = new bool[count];

		for (int i = 0; i < count; i++)
		{
			CalculateBoneTransformRecursive(
				i,
				template,
				boneLookup,
				results,
				calculated,
				calculating,
				animationPose
			);
		}

		return results;
	}

	private void CalculateBoneTransformRecursive(
		int index,
		AnimTemplate template,
		Dictionary<uint, int> boneLookup,
		BoneTransform[] results,
		bool[] calculated,
		bool[] calculating,
		BoneAnimationPose[] animationPose)
	{
		if (calculated[index])
			return;

		if (calculating[index])
			throw new Exception(
				"A circular bone-parent relationship was found."
			);

		calculating[index] = true;

		AnimBone bone = template.Bones[index];

		if (index >= template.BonesDyn.Length)
		{
			throw new Exception(
				"Missing dynamic bone data for bone index " + index +
				" (key 0x" + bone.Key.StringID.ToString("X8") + ")."
			);
		}

		AnimBoneDyn dynamicBone = template.BonesDyn[index];

		Vector2 localPosition = new Vector2(
			dynamicBone.Position.X,
			dynamicBone.Position.Y
		);

		float localAngle = dynamicBone.Angle.Value;

		Vector2 localScale = new Vector2(
			dynamicBone.Scale.X,
			dynamicBone.Scale.Y
		);

		if (index < animationPose.Length)
		{
			BoneAnimationPose pose = animationPose[index];

			if (pose.HasAnimation)
			{
				if (PasIsDelta)
				{
					localPosition += pose.Position;
					localAngle += pose.Rotation;
					localScale = new Vector2(
						localScale.X * pose.Scale.X,
						localScale.Y * pose.Scale.Y
					);
				}
				else
				{
					localPosition = pose.Position;
					localAngle = pose.Rotation;
					localScale = pose.Scale;
				}
			}
		}

		float boneLength =
			dynamicBone.BoneLength * template.SizeMultiplier;

		uint parentKey = bone.ParentKey.StringID;

		if (UseSkeletonPoseDirectly &&
			TryGetSkeletonBoneTransform(bone, out BoneTransform skeletonBone))
		{
			results[index] = BuildBoneTransformFromSkeleton(
				skeletonBone,
				s_legendsMode || !s_useActiveBoneLengths ? boneLength : skeletonBone.BoneLength
			);

			calculating[index] = false;
			calculated[index] = true;
			return;
		}

		BoneTransform? parentTransform = null;

		if (parentKey != 0 &&
			boneLookup.TryGetValue(parentKey, out int parentIndex))
		{
			// Parent is inside this template.
			CalculateBoneTransformRecursive(
				parentIndex,
				template,
				boneLookup,
				results,
				calculated,
				calculating,
				animationPose
			);

			parentTransform = results[parentIndex];
		}
		else
		{
			if (parentKey != 0)
			{
				WarnOnce(
					"Bone 0x" + bone.Key.StringID.ToString("X8") +
					" references missing parent 0x" +
					parentKey.ToString("X8") +
					". Treating it as a root."
				);
			}

			// Template root: attach it to the skeleton so the part stays
			// connected to the rest of the character.
			if (_currentSkeleton != null && _skeletonParents != null)
			{
				bool foundInSkeleton = TryFindSkeletonIndex(
					bone, out int skeletonIndex, out bool viaKey);

				if (foundInSkeleton)
				{
					if (viaKey)
					{
						ReportOnce(
							"[bones] root tag " + bone.Tag +
							" matched the skeleton by key only.");
					}

					// Same Tag/Key in the skeleton: hang off that bone's parent.
					if (_skeletonParents[skeletonIndex] >= 0)
					{
						parentTransform = GetSkeletonTransforms()[
							_skeletonParents[skeletonIndex]];
					}
				}
				else if (parentKey != 0 &&
					_skeletonBoneLookup != null &&
					_skeletonBoneLookup.TryGetValue(
						parentKey, out int parentSkeletonIndex))
				{
					// No match for the bone itself, but its ParentKey
					// names a skeleton bone: attach there.
					parentTransform =
						GetSkeletonTransforms()[parentSkeletonIndex];

					ReportOnce(
						"[bones] root tag " + bone.Tag +
						" is not in the skeleton; attached through its " +
						"ParentKey " + parentKey.ToString("X8") + ".");
				}
				else if (parentKey != 0 &&
					TryFindSkeletonBoneByParentKeyElsewhere(
						parentKey, out int viaOtherTemplate))
				{
					// The parent lives in ANOTHER template (e.g. eyes whose
					// parent is the head bone of the head part).
					parentTransform =
						GetSkeletonTransforms()[viaOtherTemplate];

					ReportOnce(
						"[bones] root tag " + bone.Tag +
						" is not in the skeleton; attached to the skeleton " +
						"bone of its parent from another template (parentKey " +
						parentKey.ToString("X8") + ").");
				}
				else
				{
					ReportOnce(
						"[bones] DETACHED root bone: tag " + bone.Tag +
						", key " + bone.Key.StringID.ToString("X8") +
						", parentKey " + parentKey.ToString("X8") +
						". No skeleton bone matches, so this part is drawn " +
						"from its own rest pose and will not follow the body.");
				}
			}
		}

		// A root hung on a skeleton bone must not keep its template rest
		// position: that value is in the template's own authoring space (not
		// relative to the skeleton bone) and shifts the part away from the
		// body (e.g. Globox's eyes drifting left). Keep only the animation.
		if (parentTransform != null && !boneLookup.ContainsKey(parentKey))
		{
			localPosition = Vector2.Zero;

			if (index < animationPose.Length &&
				animationPose[index].HasAnimation && PasIsDelta)
			{
				localPosition = animationPose[index].Position;
			}
		}

		results[index] = BuildBoneTransform(
			parentTransform,
			localPosition,
			localAngle,
			localScale,
			boneLength
		);

		calculating[index] = false;
		calculated[index] = true;
	}

	// A template root whose ParentKey is not a skeleton bone key may point at
	// a bone of another template. Find that bone in the loaded banks and use
	// its Tag to reach the skeleton.
	private bool TryFindSkeletonBoneByParentKeyElsewhere(
		uint parentKey,
		out int skeletonIndex)
	{
		skeletonIndex = -1;

		if (_skeletonTagLookup == null)
			return false;

		if (_skeletonTagLookup.TryGetValue(
			parentKey.ToString(CultureInfo.InvariantCulture),
			out skeletonIndex))
		{
			return true;
		}

		foreach (AnimPatchBank bank in _loadedBanks.Values)
		{
			foreach (AnimTemplate template in bank.Templates)
			{
				foreach (AnimBone other in template.Bones)
				{
					if (other.Key.StringID != parentKey)
						continue;

					if (_skeletonTagLookup.TryGetValue(
						other.Tag.ToString() ?? "", out skeletonIndex))
					{
						return true;
					}
				}
			}
		}

		skeletonIndex = -1;
		return false;
	}

	// Legends has no SizeMultiplier: patch geometry is authored against the
	// template bone's rest scale, and the game converts it with
	// skeletonBone.Scale.X / templateBone.Scale.X.
	private float GetLegendsVerticalConvert(AnimTemplate template, int boneIndex)
	{
		if (_currentSkeleton == null ||
			boneIndex < 0 || boneIndex >= template.Bones.Length ||
			boneIndex >= template.BonesDyn.Length)
		{
			return 1.0f;
		}

		if (!TryFindSkeletonIndex(
			template.Bones[boneIndex], out int skeletonIndex, out _) ||
			skeletonIndex >= _currentSkeleton.BonesDyn.Length)
		{
			return 1.0f;
		}

		float templateScale = template.BonesDyn[boneIndex].Scale.X;
		float skeletonScale = _currentSkeleton.BonesDyn[skeletonIndex].Scale.X;

		if (Mathf.Abs(templateScale) < 0.00001f)
			return 1.0f;

		return skeletonScale / templateScale;
	}

	private Vector2 GetWorldPointPosition(
		AnimPatchPoint point,
		AnimTemplate template,
		Dictionary<uint, int> boneLookup,
		BoneTransform[] transforms)
	{
		Vector2 localPosition = new Vector2(
			point.Local.Position.X,
			point.Local.Position.Y
		);

		uint boneKey = point.Local.BoneId.StringID;

		if (boneKey == 0)
			return localPosition;

		if (!boneLookup.TryGetValue(boneKey, out int boneIndex))
		{
			throw new Exception(
				"Patch point 0x" +
				point.Key.StringID.ToString("X8") +
				" references missing bone 0x" +
				boneKey.ToString("X8") +
				" in its owner template."
			);
		}

		if (boneIndex < 0 || boneIndex >= transforms.Length)
		{
			throw new Exception(
				"Invalid bone transform index " + boneIndex +
				" for bone 0x" + boneKey.ToString("X8")
			);
		}

		BoneTransform bone = transforms[boneIndex];

		bool isFlipped =
			bone.ScalePreLength.X * bone.ScalePreLength.Y < 0.0f;

		// XAxis is unitDirection * Scale.X. Rebuild it from the angle so a
		// Scale.X that squashes (or flips) through ~0 cannot produce a
		// division blow-up: the old |SizeMultiplier * Scale.Y / Scale.X|
		// ratio exploded on exactly those frames.
		float scaleX = bone.Scale.X;
		float signX = scaleX < 0.0f ? -1.0f : 1.0f;

		Vector2 unitDirection = new Vector2(
			Mathf.Cos(bone.Angle),
			Mathf.Sin(bone.Angle)
		);

		Vector2 direction = unitDirection * scaleX;

		Vector2 perpendicularUnit =
			unitDirection.Rotated(Mathf.Pi * 0.5f) * signX;

		if (isFlipped)
			perpendicularUnit = -perpendicularUnit;

		float verticalScale = _legendsMode
			? Mathf.Abs(
				GetLegendsVerticalConvert(template, boneIndex) * bone.Scale.Y)
			: Mathf.Abs(template.SizeMultiplier * bone.Scale.Y);

		Vector2 vX = direction * localPosition.X;
		Vector2 vY = perpendicularUnit * verticalScale * localPosition.Y;

		return bone.Position + vX + vY;
	}

	private static string DescribeObject(object? value)
	{
		if (value == null)
			return "null";

		Type type = value.GetType();
		List<string> members = new();

		BindingFlags flags =
			BindingFlags.Instance |
			BindingFlags.Public |
			BindingFlags.NonPublic;

		foreach (FieldInfo field in type.GetFields(flags))
		{
			try
			{
				object? memberValue = field.GetValue(value);
				members.Add(field.Name + "=" + FormatMemberValue(memberValue));
			}
			catch (Exception exception)
			{
				members.Add(field.Name + "=<" + exception.GetType().Name + ">");
			}
		}

		foreach (PropertyInfo property in type.GetProperties(flags))
		{
			if (!property.CanRead || property.GetIndexParameters().Length > 0)
				continue;

			if (members.Exists(
				m => m.StartsWith(property.Name + "=", StringComparison.Ordinal)))
				continue;

			try
			{
				object? memberValue = property.GetValue(value);
				members.Add(property.Name + "=" + FormatMemberValue(memberValue));
			}
			catch (Exception exception)
			{
				members.Add(property.Name + "=<" + exception.GetType().Name + ">");
			}
		}

		if (members.Count == 0)
			return type.FullName ?? type.Name;

		return type.Name + " { " + string.Join(", ", members) + " }";
	}

	private static string FormatMemberValue(object? value)
	{
		if (value == null)
			return "null";

		Type type = value.GetType();

		if (type.IsPrimitive || type.IsEnum || value is string || value is decimal)
		{
			return Convert.ToString(
				value,
				CultureInfo.InvariantCulture
			) ?? "null";
		}

		return "<" + type.Name + ">";
	}

	private static string NormalizeSkeletonName(string pathOrName)
	{
		string name = Path.GetFileName(pathOrName.Replace('\\', '/'))
			.ToLowerInvariant();

		if (name.EndsWith(".ckd"))
			name = name.Substring(0, name.Length - 4);

		return name;
	}

	// Makes a skeleton the active one: builds the tag / key / parent lookups
	// every bone calculation relies on.
	private void ActivateSkeleton(AnimSkeleton skeleton)
	{
		_currentSkeleton = skeleton;

		_skeletonBoneLookup = new Dictionary<uint, int>();
		_skeletonTagLookup = new Dictionary<string, int>();
		_skeletonParents = new int[skeleton.Bones.Length];
		_skeletonTransforms = null;
		_boneLengthOverride = null;
		_transformCache.Clear();

		for (int i = 0; i < skeleton.Bones.Length; i++)
			_skeletonBoneLookup[skeleton.Bones[i].Key.StringID] = i;

		for (int i = 0; i < skeleton.Bones.Length; i++)
		{
			string tag = skeleton.Bones[i].Tag.ToString() ?? "";

			if (_skeletonTagLookup.ContainsKey(tag))
			{
				WarnOnce(
					"[skeleton] duplicate bone tag " + tag +
					" (bones " + _skeletonTagLookup[tag] + " and " + i +
					"); the later one is used.");
			}

			_skeletonTagLookup[tag] = i;

			_skeletonParents[i] =
				_skeletonBoneLookup.TryGetValue(
					skeleton.Bones[i].ParentKey.StringID,
					out int parentIndex)
					? parentIndex
					: -1;
		}

		for (int i = 0; i < skeleton.Bones.Length; i++)
		{
			Log(
				"SKL bone ", i,
				" key=", skeleton.Bones[i].Key.StringID,
				" parent=", skeleton.Bones[i].ParentKey.StringID,
				" parentIndex=", _skeletonParents[i],
				" tag=", skeleton.Bones[i].Tag,
				" localPos=", skeleton.BonesDyn[i].Position.X, ",",
				skeleton.BonesDyn[i].Position.Y,
				" angle=", skeleton.BonesDyn[i].Angle.Value,
				" length=", skeleton.BonesDyn[i].BoneLength
			);
		}
	}

	// Loads every other *.skl.ckd in the same folder, so an animation can be
	// matched with the skeleton it was authored for.
	private void LoadSiblingSkeletons(string skeletonPath)
	{
		string? directory = Path.GetDirectoryName(skeletonPath);

		if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
			return;

		foreach (string file in Directory.GetFiles(directory, "*.skl.ckd"))
		{
			string name = NormalizeSkeletonName(file);

			if (_loadedSkeletons.ContainsKey(name))
				continue;

			try
			{
				_loadedSkeletons[name] = SklParser.Read(
					PrepareLegends(file, LegendsConverter.FileKind.Skl));
				GD.Print("Also loaded skeleton: ", name);
			}
			catch (Exception exception)
			{
				GD.PushWarning(
					"Could not read skeleton " + file + ": " + exception.Message);
			}
		}
	}

	// ANM files (Origins layout) embed the path of the skeleton they were
	// authored for as a length-prefixed string ending in ".skl". Scan for it
	// instead of depending on the exact layout of the sections before it.
	private static string? TryFindSkeletonPathInAnm(string anmPath)
	{
		byte[] data = File.ReadAllBytes(anmPath);

		// UTF-16BE ".skl", then 8-bit ".skl".
		byte[][] needles =
		{
			new byte[] { 0x00, 0x2E, 0x00, 0x73, 0x00, 0x6B, 0x00, 0x6C },
			new byte[] { 0x2E, 0x73, 0x6B, 0x6C }
		};

		for (int n = 0; n < needles.Length; n++)
		{
			byte[] needle = needles[n];
			int width = n == 0 ? 2 : 1;

			for (int i = 0; i + needle.Length <= data.Length; i++)
			{
				bool match = true;

				for (int k = 0; k < needle.Length; k++)
				{
					if (data[i + k] != needle[k])
					{
						match = false;
						break;
					}
				}

				if (!match)
					continue;

				int end = i + needle.Length;

				for (int chars = 4; chars <= 400; chars++)
				{
					int start = end - chars * width;

					if (start < 4)
						break;

					uint prefix = System.Buffers.Binary.BinaryPrimitives
						.ReadUInt32BigEndian(data.AsSpan(start - 4, 4));

					if (prefix != (uint)chars)
						continue;

					bool printable = true;

					for (int c = 0; c < chars; c++)
					{
						int offset = start + c * width;

						if (width == 2 && data[offset] != 0)
						{
							printable = false;
							break;
						}

						byte low = data[offset + width - 1];

						if (low < 0x20 || low > 0x7E)
						{
							printable = false;
							break;
						}
					}

					if (!printable)
						continue;

					return width == 2
						? System.Text.Encoding.BigEndianUnicode
							.GetString(data, start, chars * 2)
						: System.Text.Encoding.ASCII
							.GetString(data, start, chars);
				}
			}
		}

		return null;
	}

	// Each animation belongs to ONE skeleton. Using a different one shifts
	// every bone index, which is what detaches parts in some animations.
	private void SelectSkeletonForAnimation(string animationPath)
	{
		string animationName = Path.GetFileName(animationPath);

		if (!_animationSkeletonNames.TryGetValue(
			animationPath, out string? wanted))
		{
			SelectSkeletonByBoneCount(animationPath);
			return;
		}

		if (_loadedSkeletons.TryGetValue(wanted, out AnimSkeleton? skeleton))
		{
			if (!ReferenceEquals(skeleton, _currentSkeleton))
			{
				ActivateSkeleton(skeleton);
				_fitValid = false;

				GD.Print(
					"[skeleton] ", animationName,
					" was authored for ", wanted, ": switched to it.");
			}
			else
			{
				ReportOnce(
					"[skeleton] " + animationName + " uses " + wanted +
					" (already active).");
			}
		}
		else
		{
			WarnOnce(
				"[skeleton] " + animationName + " was authored for '" +
				wanted + "', which was not found next to the loaded files. " +
				"Trying a skeleton with the same bone count instead; put that " +
				".skl.ckd in the same folder and reload for exact results.");

			SelectSkeletonByBoneCount(animationPath);
		}
	}

	// Fallback when the ANM's own skeleton is unknown: the track bone lists
	// are indexed by skeleton bone, so a skeleton with the same number of
	// bones is the best candidate. The active one wins when it already fits.
	private void SelectSkeletonByBoneCount(string animationPath)
	{
		if (!_loadedAnimations.TryGetValue(
			animationPath, out AnimTrack animation))
		{
			return;
		}

		int wantedCount = animation.BonesLists.Count;

		if (_currentSkeleton != null &&
			_currentSkeleton.Bones.Length == wantedCount)
		{
			return;
		}

		foreach (KeyValuePair<string, AnimSkeleton> candidate in _loadedSkeletons)
		{
			if (candidate.Value.Bones.Length != wantedCount)
				continue;

			ActivateSkeleton(candidate.Value);
			_fitValid = false;

			GD.Print(
				"[skeleton] ", Path.GetFileName(animationPath),
				": switched to '", candidate.Key,
				"' (same bone count: ", wantedCount, ").");

			return;
		}
	}

	private void ReadSklFile(string path)
	{
		try
		{
			AnimSkeleton skeleton = SklParser.Read(
				PrepareLegends(path, LegendsConverter.FileKind.Skl));

			_loadedSkeletons[NormalizeSkeletonName(path)] = skeleton;
			ActivateSkeleton(skeleton);

			GD.Print("Successfully parsed SKL: ", Path.GetFileName(path));

			// Make the skeletons the animations were authored for available
			// before the animations are discovered and matched to them.
			LoadSiblingSkeletons(path);

			DiscoverAnimationsInDirectory(path);
		}
		catch (Exception exception)
		{
			_currentSkeleton = null;
			_skeletonBoneLookup = null;
			_skeletonTagLookup = null;
			_skeletonParents = null;
			_skeletonTransforms = null;
			GD.PushError("SKL parsing failed for " + path + "\n" + exception);
		}
	}

	private void PopulateTemplateList(AnimPatchBank bank)
	{
		_templateList.Clear();
		_templateListBank = bank;

		for (int i = 0; i < bank.Templates.Length; i++)
			_templateList.AddItem(GetTemplateListLabel(bank, i));

		if (bank.Templates.Length > 0)
		{
			_templateList.Select(0);
			ShowTemplateDetails(0);
		}
		else
		{
			_templateDetails.Text =
				"This animation bank contains no templates.";
		}
	}

	private void OnTemplateSelected(long index)
	{
		int selectedIndex = (int)index;

		_selectedTemplateIndex = selectedIndex;

		// Clicking a part isolates it; the checkbox returns to the full character.
		if (_fullCharacter)
		{
			_fullCharacter = false;
			_fullCharacterToggle?.SetPressedNoSignal(false);
		}

		_fitValid = false;

		if (_previewDisplayBank != null)
			_uvView.SetHighlight(
				_previewDisplayBank.BankId.StringID,
				selectedIndex);

		ShowTemplateDetails(selectedIndex);
		BuildSelectedTemplatePreview(selectedIndex);
	}

	private void ShowTemplateDetails(int index)
	{
		AnimPatchBank? bank = _previewDisplayBank ?? _currentBank;

		if (bank == null)
			return;

		if (index < 0 || index >= bank.Templates.Length)
			return;

		AnimTemplate template = bank.Templates[index];

		string templateName = GetTemplateName(bank, index);
		string templateHeader = TryGetTemplateKey(bank, index, out uint templateKey)
			? "Template " + index + "  [0x" + templateKey.ToString("X8") + "]"
			: "Template " + index;

		if (_templateNameEdit != null)
		{
			bool named = templateKey != 0 && _templateNames.ContainsKey(templateKey);
			_templateNameEdit.Text = named ? templateName : "";
		}

		_templateDetails.Text =
			(templateName == "Template " + index
				? templateHeader
				: templateName + "\n" + templateHeader) + "\n\n" +
			"Size Multiplier: " + template.SizeMultiplier + "\n" +
			"Bone Keys: " + template.BoneKeys.Keys.Length + "\n" +
			"Bone Values: " + template.BoneKeys.Values.Length + "\n" +
			"Bones: " + template.Bones.Length + "\n" +
			"Dynamic Bones: " + template.BonesDyn.Length + "\n" +
			"Patch Points: " + template.PatchPoints.Length + "\n" +
			"Patches: " + template.Patches.Length;

		_statusLabel.Text =
			"Selected animation template: " + templateName;
	}

	public override void _Process(double delta)
	{
		if (_selectedAnimation == null)
			return;

		if (_selectedAnimation.Length <= 0.0f)
			return;

		// Paused: the slider / controls rebuild the preview on demand.
		if (_playbackPaused)
			return;

		_animationPlaybackFrame +=
			(float)delta * _playbackFps;

		if (_animationPlaybackFrame >= _selectedAnimation.Length)
		{
			_animationPlaybackFrame %= _selectedAnimation.Length;
		}

		_frameSlider?.SetValueNoSignal(_animationPlaybackFrame);

		BuildSelectedTemplatePreview(_selectedTemplateIndex);
	}

	private void OnFadeScaleChanged(double value)
	{
		s_zalAlphaDivisor = Mathf.Max(1.0f, (float)value);

		// Playing: the next frame picks it up. Paused: redraw the current frame now.
		if (_playbackPaused && _selectedAnimation != null)
			BuildSelectedTemplatePreview(_selectedTemplateIndex);
	}

	private void OnFpsChanged(double value)
	{
		_playbackFps = (float)value;

		if (_playbackPaused && _selectedAnimation != null)
			BuildSelectedTemplatePreview(_selectedTemplateIndex);
	}

	private void OnPauseToggled(bool pressed)
	{
		_playbackPaused = pressed;
	}

	// Scrubbing pauses playback so a single frame can be compared with the
	// game.
	private void OnFrameSliderChanged(double value)
	{
		_animationPlaybackFrame = (float)value;
		_playbackPaused = true;
		_pauseToggle?.SetPressedNoSignal(true);

		if (_selectedAnimation != null)
			BuildSelectedTemplatePreview(_selectedTemplateIndex);
	}

	private void OnFullCharacterToggled(bool pressed)
	{
		_fullCharacter = pressed;
		_fitValid = false;

		if (_previewDisplayBank != null)
			_uvView.SetHighlight(
				_previewDisplayBank.BankId.StringID,
				pressed ? -1 : _selectedTemplateIndex);

		BuildSelectedTemplatePreview(_selectedTemplateIndex);
	}

	private void OnFileItemSelected(long index)
	{
		UpdateSelectedFileProperties((int)index);

		if (index >= 0 && index < _assetPaths.Count)
		{
			_statusLabel.Text =
				"Selected asset: " +
				Path.GetFileName(_assetPaths[(int)index]);
		}
	}
}
