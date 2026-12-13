
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
	public class AnimBoneDyn : BinarySerializable
	{
		public UbiVec2 GlobalPosition { get; set; } = new();

		public float GlobalAngle { get; set; }

		public float BoneLength { get; set; } = 1f;

		public UbiVec2 Position { get; set; } = new();

		public UbiAngle Angle { get; set; } = new();

		public float Z { get; set; }

		public UbiVec2 Scale { get; set; } = new();

		public float Alpha { get; set; }

		public override void SerializeImpl(SerializerObject s)
		{
			GlobalPosition = s.SerializeObject<UbiVec2>(
				GlobalPosition,
				name: nameof(GlobalPosition)
			);

			GlobalAngle = s.Serialize<float>(
				GlobalAngle,
				name: nameof(GlobalAngle)
			);

			BoneLength = s.Serialize<float>(
				BoneLength,
				name: nameof(BoneLength)
			);

			Position = s.SerializeObject<UbiVec2>(
				Position,
				name: nameof(Position)
			);

			Angle = s.SerializeObject<UbiAngle>(
				Angle,
				name: nameof(Angle)
			);

			Z = s.Serialize<float>(
				Z,
				name: nameof(Z)
			);

			Scale = s.SerializeObject<UbiVec2>(
				Scale,
				name: nameof(Scale)
			);

			Alpha = s.Serialize<float>(
				Alpha,
				name: nameof(Alpha)
			);
		}
	}
}
