
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class AnimSkeleton : BinarySerializable
    {
        public const uint VersionLegends = 0xF;

        public uint Version { get; set; }

        public UbiStringID[] BoneTags { get; set; } = [];
        public UbiStringID[] BoneIndices { get; set; } = [];

        public UbiStringID[] BoneTags2 { get; set; } = [];
        public UbiStringID[] BoneIndices2 { get; set; } = [];

        public UbiStringID[] SubskeletonTags { get; set; } = [];
        public UbiStringID[] SubskeletonIndices { get; set; } = [];

        public AnimBone[] Bones { get; set; } = [];
        public AnimBoneDyn[] BonesDyn { get; set; } = [];

        public byte[][] SubskeletonConfigs { get; set; } = [];

        public uint BankId0 { get; set; }
        public uint BankId { get; set; }

        public AnimPolylineBank? Bank { get; set; }

        public override void SerializeImpl(SerializerObject s)
        {
            Version = s.Serialize<uint>(
                Version,
                name: nameof(Version)
            );

            BoneTags = SerializeStringIDArray(
                s, BoneTags, nameof(BoneTags));

            BoneIndices = SerializeStringIDArray(
                s, BoneIndices, nameof(BoneIndices));

            BoneTags2 = SerializeStringIDArray(
                s, BoneTags2, nameof(BoneTags2));

            BoneIndices2 = SerializeStringIDArray(
                s, BoneIndices2, nameof(BoneIndices2));

            // Rayman Jungle Run uses the RO engine layout.
            // Subskeleton fields are not serialized in this layout.

            uint boneCount = s.Serialize<uint>(
                (uint)Bones.Length,
                name: "BoneCount"
            );

            Bones = s.SerializeObjectArray<AnimBone>(
                Bones,
                boneCount,
                onPreSerialize: (System.Action<AnimBone>)null,
                name: nameof(Bones)
            );

            uint bonesDynCount = s.Serialize<uint>(
                (uint)BonesDyn.Length,
                name: "BonesDynCount"
            );

            BonesDyn = s.SerializeObjectArray<AnimBoneDyn>(
                BonesDyn,
                bonesDynCount,
                onPreSerialize: (System.Action<AnimBoneDyn>)null,
                name: nameof(BonesDyn)
            );

            // RO layout includes BankId0.
            BankId0 = s.Serialize<uint>(
                BankId0,
                name: nameof(BankId0)
            );

            BankId = s.Serialize<uint>(
                BankId,
                name: nameof(BankId)
            );

            // Nullable bank serialization is not implemented yet.
        }

        private static UbiStringID[] SerializeStringIDArray(
            SerializerObject s,
            UbiStringID[] values,
            string name)
        {
            uint count = s.Serialize<uint>(
                (uint)values.Length,
                name: $"{name}Count"
            );

            return s.SerializeObjectArray<UbiStringID>(
                values,
                count,
                onPreSerialize: (System.Action<UbiStringID>)null,
                name: name
            );
        }
    }
}
