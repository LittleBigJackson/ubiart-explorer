
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class AnimTemplate : BinarySerializable
    {
        public UbiKeyArray BoneKeys { get; set; } = new();
        public float SizeMultiplier { get; set; } = 1f;
        public AnimBone[] Bones { get; set; } = [];
        public AnimBoneDyn[] BonesDyn { get; set; } = [];
        public AnimPatchPoint[] PatchPoints { get; set; } = [];
        public AnimPatch[] Patches { get; set; } = [];

        public override void SerializeImpl(SerializerObject s)
        {
            BoneKeys = s.SerializeObject<UbiKeyArray>(
                BoneKeys,
                name: nameof(BoneKeys)
            );

            SizeMultiplier = s.Serialize<float>(
                SizeMultiplier,
                name: nameof(SizeMultiplier)
            );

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

            uint patchPointCount = s.Serialize<uint>(
                (uint)PatchPoints.Length,
                name: "PatchPointCount"
            );

            PatchPoints = s.SerializeObjectArray<AnimPatchPoint>(
                PatchPoints,
                patchPointCount,
                onPreSerialize: (System.Action<AnimPatchPoint>)null,
                name: nameof(PatchPoints)
            );

            uint patchCount = s.Serialize<uint>(
                (uint)Patches.Length,
                name: "PatchCount"
            );

            Patches = s.SerializeObjectArray<AnimPatch>(
                Patches,
                patchCount,
                onPreSerialize: (System.Action<AnimPatch>)null,
                name: nameof(Patches)
            );
        }
    }
}
