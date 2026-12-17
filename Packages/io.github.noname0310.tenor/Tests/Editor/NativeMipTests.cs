using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEngine;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
        private TextureError Half(Texture2D full, Texture2D half,
            TextureMeaning meaning = TextureMeaning.Color, TextureChannels channels = TextureChannels.All) =>
            metrics.Error(full, half, meaning, 0, 0, .5f, channels, nativeHalfResolution: true);

        [TestCase(TextureWrapMode.Repeat)]
        [TestCase(TextureWrapMode.Clamp)]
        [TestCase(TextureWrapMode.Mirror)]
        public void NativeMipPeakDistinguishesBilinearPhaseFromMissingInk(TextureWrapMode wrap)
        {
            if (QualitySettings.activeColorSpace != ColorSpace.Linear)
                Assert.Ignore("This test uses a linear-light bilinear blend.");
            var image = Make(128, 128, (x,y) => x < 64 ? Color.white : Color.black, false);
            image.wrapMode = wrap;
            var reduced = Own(TextureMipChain.Read(image).CopyFrom(1));
            var raw = metrics.Error(image, reduced, TextureMeaning.Color, 0, 0, .5f);
            var adjusted = Half(image, reduced);
            Assert.That(raw.Peak, Is.GreaterThan(.4f));
            Assert.That(adjusted.Peak, Is.InRange(.13f, .21f));
            Assert.That(adjusted.Rms, Is.EqualTo(raw.Rms).Within(.00001));
            Assert.That(adjusted.Outliers, Is.EqualTo(raw.Outliers).Within(.00001));
            Assert.That(adjusted.Coverage, Is.EqualTo(raw.Coverage));
            Assert.That(Half(image, reduced, channels: TextureChannels.Red).Peak, Is.EqualTo(raw.Peak).Within(.00001));
            Assert.That(metrics.Error(image, reduced, TextureMeaning.Color, 0, 0, .5f).Peak,
                Is.EqualTo(raw.Peak).Within(.00001));
        }

        [Test]
        public void NativeMipCannotHideEitherMissingOrInventedDetails()
        {
            var image = Make(256, 128, (x,y) => x == 51 && y == 33 ? Color.white : Color.black, false);
            var reduced = Make(128, 64, (_,__) => Color.black, false);
            Assert.That(Half(image, reduced).Peak, Is.GreaterThan(.9f));
            image.SetPixel(51,33,Color.black);
            image.Apply();
            reduced.SetPixel(12,18,Color.white);
            reduced.Apply();
            Assert.That(Half(image, reduced).Peak, Is.GreaterThan(.4f));
            Assert.That(Half(image, reduced).Risk(TextureQuality.Compact, TextureMeaning.Color), Is.GreaterThan(1));
        }

        [Test]
        public void NativeMipDoesNotDiscountAlphaCutoffsMasksOrNormalDirections()
        {
            var image = Make(128, 64, (x,y) => x < 62 ? Color.white : Color.clear, false);
            var reduced = Own(TextureMipChain.Read(image).CopyFrom(1));
            foreach (var kind in new[] { TextureMeaning.Color, TextureMeaning.Data, TextureMeaning.Normal })
            {
                var a = metrics.Error(image, reduced, kind, 0, 0, .5f);
                var b = Half(image, reduced, kind);
                if (kind != TextureMeaning.Color) Assert.That(b.Peak, Is.EqualTo(a.Peak).Within(.00001));
                Assert.That(b.PeakAlpha, Is.EqualTo(a.PeakAlpha).Within(.00001));
                Assert.That(b.Alpha, Is.EqualTo(a.Alpha).Within(.00001));
                Assert.That(b.Boundaries, Is.EqualTo(a.Boundaries));
                Assert.That(b.Coverage, Is.EqualTo(a.Coverage));
            }
        }

        [Test]
        public void NativeMipStillChargesTheWholePattern()
        {
            var image = Make(256,128,(x,y) => (x & 2) == 0 ? Color.white : Color.black, false);
            var reduced = Own(TextureMipChain.Read(image).CopyFrom(1));
            var e = Half(image, reduced);
            Assert.That(e.Risk(TextureQuality.Compact, TextureMeaning.Color), Is.GreaterThan(1));
        }
    }
}
