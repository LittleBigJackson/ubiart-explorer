namespace UbiArtExplorer.Formats
{
    public class AnimTrackBoneZAL
    {
        public ushort Frame { get; set; }
        public float Z { get; set; }
        public short Alpha { get; set; }
        public int OriginsInt { get; set; }

        public float AlphaValue => Alpha / 255f;
    }
}