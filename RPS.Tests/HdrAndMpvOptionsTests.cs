using RPS.Media;
using Xunit;

namespace RPS.Tests
{
    public class HdrAndMpvOptionsTests
    {
        [Fact]
        public void ResolveEffectiveHdrOutput_RespectsAutoSdrAndHdrModes()
        {
            var hdrMonitor = new MonitorColorInfo { IsHdrEnabled = true, SdrWhiteNits = 240 };
            var sdrMonitor = new MonitorColorInfo { IsHdrEnabled = false, SdrWhiteNits = 80 };

            var autoOnHdr = DisplayColorInspector.ResolveEffectiveHdrOutput(HdrMode.Auto, hdrMonitor);
            Assert.True(autoOnHdr.OutputHdr);
            Assert.Equal(240, autoOnHdr.SdrWhiteNits);

            var forcedSdrOnHdr = DisplayColorInspector.ResolveEffectiveHdrOutput(HdrMode.Sdr, hdrMonitor);
            Assert.False(forcedSdrOnHdr.OutputHdr);

            var forcedHdrOnSdr = DisplayColorInspector.ResolveEffectiveHdrOutput(HdrMode.Hdr, sdrMonitor, overrideSdrWhiteNits: 300);
            Assert.True(forcedHdrOnSdr.OutputHdr);
            Assert.Equal(300, forcedHdrOnSdr.SdrWhiteNits);
        }

        [Fact]
        public void BuildColorAndPlaybackOptions_ConfiguresToneMappingAndD3D11()
        {
            var sdrOpts = MpvMediaView.BuildColorAndPlaybackOptions(effectiveHdr: false, sdrWhiteNits: 203, toneMapping: "bt.2446a", hwDecode: true);
            Assert.Equal("gpu-next", sdrOpts["vo"]);
            Assert.Equal("d3d11", sdrOpts["gpu-api"]);
            Assert.Equal("yes", sdrOpts["d3d11-flip"]);
            Assert.Equal("d3d11va", sdrOpts["hwdec"]);
            Assert.Equal("all", sdrOpts["hwdec-codecs"]);
            Assert.Equal("audio", sdrOpts["video-sync"]);
            Assert.Equal("no", sdrOpts["interpolation"]);
            Assert.Equal("no", sdrOpts["hdr-compute-peak"]);
            Assert.Equal("bilinear", sdrOpts["cscale"]);
            Assert.Equal("no", sdrOpts["target-colorspace-hint"]);
            Assert.Equal("bt.709", sdrOpts["target-prim"]);
            Assert.Equal("bt.2446a", sdrOpts["tone-mapping"]);

            var hdrOpts = MpvMediaView.BuildColorAndPlaybackOptions(effectiveHdr: true, sdrWhiteNits: 240, toneMapping: "spline", hwDecode: true);
            Assert.Equal("yes", hdrOpts["target-colorspace-hint"]);
            Assert.Equal("240", hdrOpts["target-peak"]);
            Assert.Equal("no", hdrOpts["hdr-compute-peak"]);
        }
    }
}
