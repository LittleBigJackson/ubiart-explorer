using BinarySerializer;

namespace UbiArtExplorer.Formats
{
	public class AnimBone : BinarySerializable
	{
		public UbiLink Key { get; set; } = new();
		public UbiStringID Tag { get; set; } = new();
		public byte Flags { get; set; }
		public UbiLink[] PointLinks { get; set; } = [];
		public UbiLink ParentKey { get; set; } = new();

		public override void SerializeImpl(SerializerObject s)
		{
			Key = s.SerializeObject<UbiLink>(
				Key,
				name: nameof(Key)
			);

			Tag = s.SerializeObject<UbiStringID>(
				Tag,
				name: nameof(Tag)
			);

			Flags = s.Serialize<byte>(
				Flags,
				name: nameof(Flags)
			);

			uint pointLinkCount = s.Serialize<uint>(
				(uint)PointLinks.Length,
				name: "PointLinkCount"
			);

			PointLinks = s.SerializeObjectArray<UbiLink>(
				PointLinks,
				pointLinkCount,
				onPreSerialize: (System.Action<UbiLink>)null,
				name: nameof(PointLinks)
			);

			ParentKey = s.SerializeObject<UbiLink>(
				ParentKey,
				name: nameof(ParentKey)
			);
		}
	}
}
