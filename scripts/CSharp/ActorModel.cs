using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using UbiArtExplorer.Formats;

namespace UbiArtExplorer.Scenes
{
	/// <summary>A posed actor: its template data plus the patch draws of one animation frame.</summary>
	public sealed class ActorModel
	{
		public string Error = "";                 // empty = drawable
		public ActorTemplateInfo? Template;
		public string AnimationName = "";
		public List<ActorPoser.PatchDraw> Draws = new();   // sorted back to front
		public Vector3 Min, Max;
		public List<string> Notes = new();
		public bool Ok => Error.Length == 0 && Draws.Count > 0;

		// ---- which animation the draws were posed with
		public string AnimationPath = "";                      // ubi path of that animation
		public bool AnimationIsDefault;                        // true = the template's own default animation, false = guessed or chosen
		public List<string> AnimationChoices = new();          // every animation of the template: default first, then best rest pose first
		public HashSet<Texture2D> AdditiveTextures = new();    // textures of banks whose shader looks additive (glows, fx)

		// ---- animation: everything needed to pose the actor again at another frame
		public float Length;                       // animation length in frames (0 = not animatable)
		internal ActorPoser? Poser;
		internal Dictionary<uint, AnimPatchBank>? BanksById;
		internal Dictionary<uint, Texture2D>? TexturesById;
		float _cachedFrame = -1f;
		List<ActorPoser.PatchDraw>? _cachedDraws;

		public bool CanAnimate => Poser != null && BanksById != null && TexturesById != null && Length > 0f;

		/// <summary>The draws at one frame, back to front. The last frame is cached, so every copy of one
		/// actor in the scene shares a single pose per tick. Null when posing fails.</summary>
		public List<ActorPoser.PatchDraw>? PoseAt(float frame)
		{
			if (!CanAnimate) return null;
			if (_cachedDraws != null && Mathf.IsEqualApprox(_cachedFrame, frame)) return _cachedDraws;

			try
			{
				_cachedDraws = Poser!.Pose(frame, BanksById!, TexturesById!).OrderBy(d => d.Z).ToList();
				_cachedFrame = frame;
				return _cachedDraws;
			}
			catch (Exception e)
			{
				GD.PushWarning("Pose failed at frame " + frame + ": " + e.Message);
				return null;
			}
		}
	}

	/// <summary>
	/// Loads everything an actor template names (skeleton, PBK banks + textures, default animation) and poses
	/// it at frame 0. Mirrors what ubi-canvas does for AnimLightComponent: banks are addressed by the template's
	/// bank ids, the skeleton comes from the template, the animation is the template's default one.
	/// Everything is cached by file, so 100 copies of one enemy cost one load.
	/// </summary>
	public sealed class ActorLoader
	{
		readonly AssetIndex _index;
		readonly Func<string, Texture2D?> _loadTexture;      // cooked texture file -> texture (cached by the caller)

		readonly Dictionary<string, ActorModel> _models = new(StringComparer.OrdinalIgnoreCase);
		readonly Dictionary<string, AnimPatchBank?> _banks = new(StringComparer.OrdinalIgnoreCase);
		readonly Dictionary<string, AnimSkeleton?> _skeletons = new(StringComparer.OrdinalIgnoreCase);
		readonly Dictionary<string, AnimTrack?> _tracks = new(StringComparer.OrdinalIgnoreCase);
		readonly Dictionary<string, string> _animOverrides = new(StringComparer.OrdinalIgnoreCase);   // template -> animation picked by the user

		public ActorLoader(AssetIndex index, Func<string, Texture2D?> loadTexture)
		{
			_index = index;
			_loadTexture = loadTexture;
		}

		public void Clear()
		{
			_models.Clear(); _banks.Clear(); _skeletons.Clear(); _tracks.Clear();
		}

		public ActorModel Get(string templatePath)
		{
			if (_models.TryGetValue(templatePath, out ActorModel? cached)) return cached;

			ActorModel model;

			try { model = Build(templatePath); }
			catch (Exception e) { model = new ActorModel { Error = e.GetType().Name + ": " + e.Message }; }

			_models[templatePath] = model;
			return model;
		}

		/// <summary>Poses a template with another of its animations. Returns the new model (already cached for
		/// every later Get), or null when that animation cannot be loaded; the old model stays in place then.</summary>
		public ActorModel? Reanimate(string templatePath, string animationPath)
		{
			_animOverrides.TryGetValue(templatePath, out string? previous);
			_animOverrides[templatePath] = animationPath;

			ActorModel? model = null;

			try { model = Build(templatePath); }
			catch (Exception e) { GD.PushWarning("Reanimate " + templatePath + ": " + e.Message); }

			if (model != null && model.Ok && string.Equals(model.AnimationPath, animationPath, StringComparison.OrdinalIgnoreCase))
			{
				_models[templatePath] = model;
				return model;
			}

			if (previous != null) _animOverrides[templatePath] = previous;
			else _animOverrides.Remove(templatePath);

			return null;
		}

		static bool IsAdditiveShader(string shader)
		{
			if (shader.Length == 0) return false;
			string file = shader.Replace('\\', '/');
			file = file.Substring(file.LastIndexOf('/') + 1).ToLowerInvariant();
			return file.Contains("add");
		}

		ActorModel Build(string templatePath)
		{
			var model = new ActorModel();

			var (tplFile, _) = _index.Resolve(templatePath);
			if (tplFile == null) { model.Error = "template file not found"; return model; }

			ActorTemplateInfo? info = ActorTemplateReader.Read(File.ReadAllBytes(tplFile));
			if (info == null) { model.Error = "no animation component (skeleton / banks) in this template"; return model; }
			model.Template = info;

			// ---- skeleton
			AnimSkeleton? skeleton = LoadSkeleton(info.Skeleton);
			if (skeleton == null) { model.Error = "skeleton not loaded: " + info.Skeleton; return model; }

			// ---- banks (PBK + texture), addressed both by the template's bank id and by the PBK's own header id
			var banksById = new Dictionary<uint, AnimPatchBank>();
			var texturesById = new Dictionary<uint, Texture2D>();

			foreach (ActorBankInfo entry in info.Banks)
			{
				AnimPatchBank? bank = LoadBank(entry.Pbk);
				if (bank == null) { model.Notes.Add("pbk missing: " + entry.Pbk); continue; }

				Texture2D? texture = null;

				foreach (string texturePath in entry.Textures)
				{
					var (file, _) = _index.Resolve(texturePath);
					if (file == null) continue;
					texture = _loadTexture(file);
					if (texture != null) break;
				}

				if (texture == null) { model.Notes.Add("texture missing for bank " + entry.Id.ToString("X8")); continue; }

				banksById[entry.Id] = bank;
				texturesById[entry.Id] = texture;

				if (entry.Shader.Length > 0)
				{
					string shaderName = entry.Shader.Substring(entry.Shader.LastIndexOf('/') + 1);
					if (!model.Notes.Contains("shader " + shaderName)) model.Notes.Add("shader " + shaderName);
					if (IsAdditiveShader(entry.Shader)) model.AdditiveTextures.Add(texture);
				}

				uint own = bank.BankId.StringID;
				if (!banksById.TryGetValue(own, out AnimPatchBank? known)) { banksById[own] = bank; texturesById[own] = texture; }
				else if (!ReferenceEquals(known, bank))
					model.Notes.Add("pbk id 0x" + own.ToString("X8") + " is shared by " + entry.Pbk + " and another pack; patches use the bank the animation names");
			}

			if (banksById.Count == 0) { model.Error = "no pack / texture could be loaded"; return model; }

			// ---- animation: the one the user picked, else the template's default, otherwise the best rest pose
			// The template's default-animation field is often a constant that names none of its animations
			// (Jacquouille, Luchador...), and the first animation in the file is usually an odd one (sucked,
			// an attack), so without a match the rest are ranked by how much they look like a rest pose
			// (shorter names first when two look equally neutral: "idle" before "idle_to_attack_left").
			string? preferred = info.DefaultAnimationPath;
			_animOverrides.TryGetValue(templatePath, out string? forced);

			var ranked = info.Animations
				.Select((a, i) => (Anim: a, Index: i, Score: RestPoseScore(a.Path)))
				.OrderBy(x => x.Score).ThenBy(x => x.Anim.Path.Length).ThenBy(x => x.Index)
				.Select(x => x.Anim)
				.ToList();

			var candidates = new List<(uint Hash, string Path)>();
			if (forced != null) candidates.Add((0u, forced));
			if (preferred != null && preferred != forced) candidates.Add((info.DefaultAnimation, preferred));
			candidates.AddRange(ranked.Where(a => a.Path != preferred && a.Path != forced));

			model.AnimationChoices = new List<string>();
			if (preferred != null) model.AnimationChoices.Add(preferred);
			model.AnimationChoices.AddRange(ranked.Select(a => a.Path));
			model.AnimationChoices = model.AnimationChoices.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

			AnimTrack? track = null;

			foreach (var candidate in candidates.Take(12))
			{
				track = LoadTrack(candidate.Path);
				if (track == null || track.Bml.Count == 0) { track = null; continue; }

				model.AnimationName = candidate.Path.Substring(candidate.Path.LastIndexOf('/') + 1);
				model.AnimationPath = candidate.Path;
				model.AnimationIsDefault = preferred != null && candidate.Path == preferred;

				if (forced == null && (preferred == null || candidate.Path != preferred))
					model.Notes.Add("template default animation not in its list, used " + model.AnimationName);
				break;
			}

			if (track == null) { model.Error = "no animation could be loaded"; return model; }

			// ---- pose
			var poser = new ActorPoser(skeleton, track);
			List<ActorPoser.PatchDraw> draws = poser.Pose(0f, banksById, texturesById);
			model.Notes.AddRange(poser.Warnings.Take(6));

			model.Draws = draws.OrderBy(d => d.Z).ToList();
			model.Poser = poser;
			model.BanksById = banksById;
			model.TexturesById = texturesById;
			model.Length = track.Length;
			model.Min = new Vector3(float.MaxValue, float.MaxValue, 0f);
			model.Max = new Vector3(float.MinValue, float.MinValue, 0f);

			foreach (var draw in model.Draws)
				foreach (Vector3 v in draw.Vertices)
				{
					model.Min = new Vector3(Mathf.Min(model.Min.X, v.X), Mathf.Min(model.Min.Y, v.Y), 0f);
					model.Max = new Vector3(Mathf.Max(model.Max.X, v.X), Mathf.Max(model.Max.Y, v.Y), 0f);
				}

			if (model.Draws.Count == 0)
			{
				model.Error = "the pose produced no geometry (" + model.AnimationName + ")";
				// why: skipped patches / unresolved bank ids, as the poser reported them
				model.Notes.AddRange(poser.Warnings.Take(3));
				GD.Print("[actor] " + templatePath + ": no geometry. " + string.Join(" | ", poser.Warnings.Take(5)) +
						 " | banks: " + string.Join(",", info.Banks.Select(b => b.Id.ToString("X8"))));
			}
			return model;
		}

		// Lower = closer to a neutral pose: stand / idle / wait, then *_stand, then anything with stand/idle/wait,
		// then loops and floating / sleeping poses, then the rest. Action and transition names count as "bad".
		static int RestPoseScore(string path)
		{
			string stem = System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant();

			string[] unwanted = { "uturn", "turn", "to_", "_to", "hit", "appear", "attack", "death", "dead", "die",
								  "laugh", "stun", "run", "walk", "jump", "fall", "sucked", "dialog", "cine", "torture",
								  "spawn", "intro", "outro", "shoot", "throw", "explo", "burn", "swim", "climb",
								  "scared", "panic", "hurt", "damage", "smash", "crash", "destroy", "wakeup", "wake_up" };
			bool bad = unwanted.Any(w => stem.Contains(w));

			string[] calm = { "stand", "idle", "wait" };
			bool calmName = calm.Any(w => stem.Contains(w));

			if (stem == "stand" || stem == "idle" || stem == "wait") return 0;
			if (!bad && (stem.EndsWith("_stand") || stem.EndsWith("_idle") || stem.EndsWith("_wait"))) return 1;
			if (!bad && calmName) return 2;
			if (calmName) return 3;

			string[] loops = { "loop", "float", "hover", "sleep", "breath", "neutral", "static", "default" };
			bool loopName = loops.Any(w => stem.Contains(w));

			if (!bad && loopName) return 4;
			if (loopName) return 5;
			return bad ? 7 : 6;
		}

		AnimSkeleton? LoadSkeleton(string ubiPath)
		{
			if (_skeletons.TryGetValue(ubiPath, out var cached)) return cached;
			AnimSkeleton? result = null;

			try
			{
				var (file, _) = _index.Resolve(ubiPath);
				if (file != null)
					result = SklParser.Read(LegendsConverter.PrepareForRead(file, LegendsConverter.FileKind.Skl, out _));
			}
			catch (Exception e) { GD.PushWarning("Skeleton " + ubiPath + ": " + e.Message); }

			_skeletons[ubiPath] = result;
			return result;
		}

		AnimPatchBank? LoadBank(string ubiPath)
		{
			if (_banks.TryGetValue(ubiPath, out var cached)) return cached;
			AnimPatchBank? result = null;

			try
			{
				var (file, _) = _index.Resolve(ubiPath);
				if (file != null)
				{
					string read = LegendsConverter.PrepareForRead(file, LegendsConverter.FileKind.Pbk, out bool converted);
					result = PbkReader.Read(read, converted);
				}
			}
			catch (Exception e) { GD.PushWarning("Pack " + ubiPath + ": " + e.Message); }

			_banks[ubiPath] = result;
			return result;
		}

		AnimTrack? LoadTrack(string ubiPath)
		{
			if (_tracks.TryGetValue(ubiPath, out var cached)) return cached;
			AnimTrack? result = null;

			try
			{
				var (file, _) = _index.Resolve(ubiPath);
				if (file != null)
					result = ANMReader.Read(LegendsConverter.PrepareForRead(file, LegendsConverter.FileKind.Anm, out _));
			}
			catch (Exception e) { GD.PushWarning("Animation " + ubiPath + ": " + e.Message); }

			_tracks[ubiPath] = result;
			return result;
		}
	}
}
