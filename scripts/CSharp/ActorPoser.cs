using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Godot;
using UbiArtExplorer.Formats;

namespace UbiArtExplorer.Scenes
{
// Headless copy of Main's character posing code (bones, patches, ZAL alpha/Z, Legends rules), so the
// scene viewer can pose an actor without the animation preview UI. The method bodies below were
// extracted unchanged from Main.cs; only the fields they use are declared here. Always Legends mode.
public sealed class ActorPoser
{
	static bool s_legendsMode = true;

	/// <summary>Rayman Legends bone rules (no bone length, ZAL alpha / 255). Off for Origins / Jungle Run data.
	/// Static, so set it before posing an actor of the other game.</summary>
	public static bool LegendsMode { get => s_legendsMode; set => s_legendsMode = value; }

	/// <summary>ZAL alpha divisor: 255 for Legends, 49 for Origins / Jungle Run (keys bottom out at -49). Same as Main's s_zalAlphaDivisor.</summary>
	public static float ZalAlphaDivisor = 255.0f;

	/// <summary>Origins only. false (default) = bone positions use the skeleton's own bone lengths, as Main does.
	/// true = lengths of the first active template that has the bone (ubi-canvas UpdateBoneLength). Pieces whose pack
	/// has other lengths than the skeleton (chrono: ~2.15x) fly apart when this is on.</summary>
	public static bool UseActiveBoneLengths = false;

	const bool ZalIsDelta = true;
	const bool UseCurvedUvs = true;
	const bool UseSkeletonPoseDirectly = true;
	const float DebugRootAngleOffset = 1.5707964f;
	const bool PasIsDelta = true;
	const bool ShortestArcRotation = false;
	const bool ApplyBoneAlpha = true;
	const float HiddenAlphaThreshold = 0.003f;   // same as Main

	AnimSkeleton? _currentSkeleton;
	Dictionary<uint, int>? _skeletonBoneLookup;
	Dictionary<string, int>? _skeletonTagLookup;
	int[]? _skeletonParents;
	BoneTransform[]? _skeletonTransforms;
	AnimTrack? _selectedAnimation;
	float _animationPlaybackFrame;

	// Origins / Jungle Run: one bone length per skeleton bone, taken from the templates active in the current
	// BML entry (bone length * template SizeMultiplier), as ubi-canvas' UpdateBoneLength does. Without it the
	// joints are placed with the skeleton's rest lengths while the patches are scaled with the template's, so
	// parts whose pack has other bone lengths (death sets...) come out stretched.
	Dictionary<int, float>? _boneLengthOverride;

	readonly Dictionary<AnimTemplate, (Dictionary<uint, int> Lookup, BoneTransform[] Transforms)> _transformCache = new();
	readonly HashSet<string> _warnedOnce = new();
	readonly Dictionary<uint, AnimPatchBank> _previewBanksById = new();
	readonly Dictionary<uint, Texture2D> _previewTexturesByBankId = new();
	readonly Dictionary<string, AnimPatchBank> _loadedBanks = new();

	/// <summary>Problems met while posing (skipped patches, unresolved bank ids...), each reported once.</summary>
	public readonly List<string> Warnings = new();

	void Log(params object[] what) { }
	void WarnOnce(string message) { if (_warnedOnce.Add(message) && Warnings.Count < 40) Warnings.Add(message); }
	void ReportOnce(string message) { if (_warnedOnce.Add("info:" + message) && Warnings.Count < 40) Warnings.Add(message); }
	/// <summary>Each loaded bank's own texture. Several PBKs can share one header id, so a patch whose target id
	/// equals its owner's id must use the owner bank and texture, not whichever bank registered the id first.</summary>
	public Dictionary<AnimPatchBank, Texture2D> TexturesByBank { get; set; } = new();
	/// <summary>PBK file stem ("rayman_a1") -> bank. Set by the baker before posing.</summary>
	public Dictionary<string, AnimPatchBank> BanksByName { get; set; } = new(StringComparer.OrdinalIgnoreCase);

	static readonly Regex SkinNameRegex = new(@"^(?<group>.+?_[a-z])(?<variant>\d+)$",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
	static readonly Regex TexturePageRegex = new(@"^(?<name>.+)_(?<page>\d+)$", RegexOptions.CultureInvariant);

	AnimPatchBank? FindBankForTextureName(string textureBaseName)
	{
		if (BanksByName.TryGetValue(textureBaseName, out AnimPatchBank? exact)) return exact;

		// Legends texture page: <bank>_<page> -> <bank>.pbk
		Match page = TexturePageRegex.Match(textureBaseName);
		if (page.Success && BanksByName.TryGetValue(page.Groups["name"].Value, out AnimPatchBank? byPage)) return byPage;

		// another skin of the same atlas group (rayman_a2 -> rayman_a1)
		Match skin = SkinNameRegex.Match(textureBaseName);
		if (!skin.Success) return null;

		string group = skin.Groups["group"].Value;
		AnimPatchBank? best = null;
		int bestVariant = int.MaxValue;

		foreach (var (name, bank) in BanksByName)
		{
			Match m = SkinNameRegex.Match(name);
			if (m.Success && string.Equals(m.Groups["group"].Value, group, StringComparison.OrdinalIgnoreCase) &&
				int.TryParse(m.Groups["variant"].Value, out int variant) && variant < bestVariant)
			{
				best = bank;
				bestVariant = variant;
			}
		}

		if (best != null)
			ReportOnce("[skins] '" + textureBaseName + "' has no PBK of its own; using the layout of its atlas group.");

		return best;
	}

	public sealed class PatchDraw
	{
		public Texture2D Texture = null!;
		public List<Vector3> Vertices = new();
		public List<Vector2> UVs = new();
		public float Z;

		// Added for UbiArt2Godot: a patch keeps the same identity on every frame, and its bone alpha
		// (0..1) is kept instead of only being used as a hide threshold.
		public float Alpha = 1.0f;
		public AnimPatchBank? OwnerBank;
		public int OwnerTemplate;
		public int PatchIndex;
	}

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

	public ActorPoser(AnimSkeleton skeleton, AnimTrack? animation)
	{
		ActivateSkeleton(skeleton);
		_selectedAnimation = animation;
	}

	/// <summary>Draws (one per patch, unsorted) of the actor at one animation frame.</summary>
	public List<PatchDraw> Pose(
		float frame,
		IReadOnlyDictionary<uint, AnimPatchBank> banksById,
		IReadOnlyDictionary<uint, Texture2D> texturesByBankId)
	{
		if (_selectedAnimation == null)
			throw new Exception("no animation");

		_previewBanksById.Clear();
		_previewTexturesByBankId.Clear();
		_loadedBanks.Clear();

		foreach (var pair in banksById) { _previewBanksById[pair.Key] = pair.Value; _loadedBanks["bank" + pair.Key.ToString("X8")] = pair.Value; }
		foreach (var pair in texturesByBankId) _previewTexturesByBankId[pair.Key] = pair.Value;

		_animationPlaybackFrame = frame;
		_transformCache.Clear();
		_skeletonTransforms = null;
		_boneLengthOverride = null;

		return CollectCharacterDraws(_selectedAnimation, frame, out _);
	}

	/// <summary>One skeleton bone at one frame, in the same space as <see cref="PatchDraw.Vertices"/>
	/// (the baker flips y the same way for bones and vertices). Used to export the skeleton as Skeleton2D.</summary>
	public sealed class SkeletonBonePose
	{
		public string Name = "";
		public int Parent = -1;          // index into the same array, -1 = root
		public Vector2 Position;         // world position of the bone start
		public float Angle;              // world angle (UbiArt convention)
		public Vector2 Scale;            // scale without the bone length
		public float BoneLength;         // distance along the bone's x axis to where its children start
	}

	/// <summary>The whole skeleton at one frame of the selected animation (rest pose when the poser has none).
	/// Bone lengths are the skeleton's own; the per-template Origins override only applies while posing patches.</summary>
	public SkeletonBonePose[] PoseSkeleton(float frame)
	{
		if (_currentSkeleton == null) return Array.Empty<SkeletonBonePose>();

		_animationPlaybackFrame = frame;
		_transformCache.Clear();
		_skeletonTransforms = null;
		_boneLengthOverride = null;

		BoneTransform[] transforms = GetSkeletonTransforms();
		var result = new SkeletonBonePose[transforms.Length];

		for (int i = 0; i < transforms.Length; i++)
		{
			result[i] = new SkeletonBonePose
			{
				Name = _currentSkeleton.Bones[i].Tag.ToString() ?? "",
				Parent = _skeletonParents![i],
				Position = transforms[i].Position,
				Angle = transforms[i].Angle,
				Scale = transforms[i].ScalePreLength,
				BoneLength = transforms[i].BoneLength
			};
		}

		_skeletonTransforms = null;   // do not leak this pose into the next Pose()
		_transformCache.Clear();
		return result;
	}

	void ActivateSkeleton(AnimSkeleton skeleton)
	{
		_currentSkeleton = skeleton;
		_skeletonBoneLookup = new Dictionary<uint, int>();
		_skeletonTagLookup = new Dictionary<string, int>();
		_skeletonParents = new int[skeleton.Bones.Length];
		_skeletonTransforms = null;
		_transformCache.Clear();

		for (int i = 0; i < skeleton.Bones.Length; i++)
			_skeletonBoneLookup[skeleton.Bones[i].Key.StringID] = i;

		for (int i = 0; i < skeleton.Bones.Length; i++)
		{
			_skeletonTagLookup[skeleton.Bones[i].Tag.ToString() ?? ""] = i;
			_skeletonParents[i] = _skeletonBoneLookup.TryGetValue(skeleton.Bones[i].ParentKey.StringID, out int parentIndex) ? parentIndex : -1;
		}
	}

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
		// Origins / Jungle Run ZAL alpha uses the same encoding (verified on the logo actor: keys 0 / -136 / -255 on a
		// bind alpha of 1.0 hide and flash the swoosh lines), so the delta model applies to both games.
		if (true)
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
				local = a.Alpha / ZalAlphaDivisor;

				if (legendsKey < amount - 1)
				{
					AnimTrackBoneZAL b = animation.BoneZAL[start + legendsKey + 1];

					if (b.Frame > a.Frame && currentFrame > a.Frame)
					{
						float t = (currentFrame - a.Frame) /
							(float)(b.Frame - a.Frame);

						local = Mathf.Lerp(
							local,
							b.Alpha / ZalAlphaDivisor,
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

	// Origins: gives every skeleton bone the length of the first active template that has it (ubi-canvas
	// UnityAnimation.UpdateBoneLength). Must run after the BML entry is resolved and before any bone is posed.
	void ApplyActiveBoneLengths(List<(AnimPatchBank Bank, int Index, uint BankId, uint TemplateId)> active)
	{
		_boneLengthOverride = null;
		_skeletonTransforms = null;
		_transformCache.Clear();

		if (s_legendsMode || !UseActiveBoneLengths || _currentSkeleton == null) return;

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

				// Origins / Jungle Run skeletons may not carry a usable bind alpha (0); keys can only lower it.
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

	// Appends every patch of one template as an individually sortable draw.
	// Returns how many patches produced geometry.
	private int CollectTemplateSurfaces(
		AnimPatchBank ownerBank,
		int ownerTemplateIndex,
		Dictionary<uint, AnimPatchBank> banksById,
		Dictionary<uint, Texture2D> texturesByBankId,
		List<PatchDraw> draws,
		uint entryBankId = 0)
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

			// A patch names its bank by the PBK's own header id. Several skin banks of one actor can share
			// that id (same atlas layout, other texture), so a lookup by id alone returns whichever was
			// registered first. When the patch points at the PBK the animation entry itself named, use the
			// entry's bank and texture, as the engine does.
			AnimPatchBank? targetBank = null;
			Texture2D? targetTexture = null;

			if (ownerBank.BankId.StringID == targetBankId &&
				TexturesByBank.TryGetValue(ownerBank, out Texture2D? ownerTexture))
			{
				targetBank = ownerBank;
				targetTexture = ownerTexture;
			}

			if (targetBank == null && entryBankId != 0 &&
				banksById.TryGetValue(entryBankId, out AnimPatchBank? entryBank) &&
				texturesByBankId.TryGetValue(entryBankId, out Texture2D? entryTexture) &&
				entryBank.BankId.StringID == targetBankId)
			{
				targetBank = entryBank;
				targetTexture = entryTexture;
			}

			if (targetBank == null && !banksById.TryGetValue(targetBankId, out targetBank))
			{
				WarnOnce(
					"Skipping patch " + patchIndex +
					": target bank 0x" + targetBankId.ToString("X8") +
					" was not loaded."
				);

				continue;
			}

			if (targetTexture == null && !texturesByBankId.TryGetValue(targetBankId, out targetTexture))
			{
				WarnOnce(
					"Skipping patch " + patchIndex +
					": no texture was loaded for target bank 0x" +
					targetBankId.ToString("X8")
				);

				continue;
			}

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

			// Hidden by the animation's alpha track (alternate faces etc.).
			float patchAlpha = ComputePatchAlpha(
				patch, ownerTemplate, boneLookup, pointByKey);

			if (patchAlpha < HiddenAlphaThreshold)
				continue;

			PatchDraw draw = new PatchDraw
			{
				Texture = targetTexture,
				Alpha = patchAlpha,
				OwnerBank = ownerBank,
				OwnerTemplate = ownerTemplateIndex,
				PatchIndex = patchIndex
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
	private AnimPatchBank? FindBankByTemplateKey(uint templateKey)
	{
		foreach (AnimPatchBank candidate in BanksByName.Values)
		{
			if (Array.IndexOf(candidate.TemplateKeys.Keys, templateKey) >= 0)
				return candidate;
		}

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
		var resolved = new List<(AnimPatchBank Bank, int Index, uint BankId, uint TemplateId)>();
		HashSet<(AnimPatchBank Bank, int Template)> drawnTemplates = new();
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
					List<AnimPatchBank> distinctBanks = (BanksByName.Count > 0 ? BanksByName.Values : _loadedBanks.Values).Distinct().ToList();

					if (distinctBanks.Count == 1)
					{
						bank = distinctBanks[0];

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

			resolved.Add((bank, templateIndex, entry.TextureBankId, entry.TemplateId));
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
					surfaces,
					item.BankId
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
				s_legendsMode || !UseActiveBoneLengths ? boneLength : skeletonBone.BoneLength   // default: the template's own length, as Main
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

		float verticalScale = s_legendsMode
			? Mathf.Abs(
				GetLegendsVerticalConvert(template, boneIndex) * bone.Scale.Y)
			: Mathf.Abs(template.SizeMultiplier * bone.Scale.Y);

		Vector2 vX = direction * localPosition.X;
		Vector2 vY = perpendicularUnit * verticalScale * localPosition.Y;

		return bone.Position + vX + vY;
	}

	private static Vector2 GetLegendsUvScale(int width, int height)
	{
		if (width <= 0 || height <= 0)
			return Vector2.One;

		// Origins / Jungle Run: both axes are normalized by the texture WIDTH (256x512 atlases have v up to 2.0,
		// 512x256 logo_demo has v up to 0.5), so only v is scaled, by width / height.
		if (!s_legendsMode)
			return new Vector2(1.0f, (float)width / height);

		// Legends: normalized to the LONGEST side.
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

}
}
