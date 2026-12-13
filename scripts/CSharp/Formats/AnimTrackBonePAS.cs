namespace UbiArtExplorer.Formats
{
    public class AnimTrackBonePAS
    {
        public ushort Frame { get; set; }
        public short Angle { get; set; }
        public short PosX { get; set; }
        public short PosY { get; set; }
        public short ScaleX { get; set; }
        public short ScaleY { get; set; }

        private const float OneOverShortMax = 0.000030518f;

        public float Rotation => Angle * OneOverShortMax;
        public float PositionX => PosX * OneOverShortMax;
        public float PositionY => PosY * OneOverShortMax;
        public float ScaleXValue => ScaleX * OneOverShortMax;
        public float ScaleYValue => ScaleY * OneOverShortMax;
    }
}