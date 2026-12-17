using System;
using System.IO;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    internal sealed class TextureBlockEncoderTests
    {
        private const string Kind = AnalysisCacheContracts.EncodedTexture;

        [Test]
        public void EncoderRejectsAMissingTailBeforeCreatingAnImage()
        {
            Assert.Throws<ArgumentException>(() => TextureBlockEncoder.Encode(new uint[16],4,4,false,
                TextureFormat.BC7,TextureCompressionQuality.Best,BuildTarget.StandaloneWindows64));
        }

        [TestCase(TextureFormat.DXT5,false)]
        [TestCase(TextureFormat.BC7,true)]
        [TestCase(TextureFormat.ASTC_6x6,false)]
        public void ReusedBlocksAreIndependentAndInvalidRecordsAreRebuilt(TextureFormat format, bool linear)
        {
            string path = Path.Combine(Path.GetTempPath(),"ALTO-BlockTest-" + Guid.NewGuid().ToString("N"));
            const TextureCompressionQuality quality = TextureCompressionQuality.Normal;
            var target = format == TextureFormat.ASTC_6x6 ? BuildTarget.Android : BuildTarget.StandaloneWindows64;
            const int side = 256;
            var rgba = new uint[(4*side*side-1)/3];
            for (int i = 0; i < rgba.Length; i++) rgba[i] = unchecked((uint)(i*3857227));
            var cache = new ContentFactCache(path,"v1",AnalysisCacheContracts.Revision);
            Texture2D first = null, second = null, third = null;
            Texture2D Encode() => TextureBlockEncoder.Encode(cache,rgba,side,side,linear,format,quality,target);
            try
            {
                first = Encode();
                Assert.That(first.format,Is.EqualTo(format));
                var blocks = first.GetRawTextureData();
                Assert.That(cache.Snapshot()[Kind].Writes,Is.EqualTo(1));
                first.wrapMode = TextureWrapMode.Mirror;
                first.LoadRawTextureData(new byte[blocks.Length]);
                second = Encode();
                Assert.That(second,Is.Not.SameAs(first));
                Assert.That(second.isDataSRGB,Is.EqualTo(!linear));
                Assert.That(second.graphicsFormat,Is.EqualTo(first.graphicsFormat));
                Assert.That(second.GetRawTextureData(),Is.EqualTo(blocks));
                Assert.That(second.wrapMode,Is.Not.EqualTo(TextureWrapMode.Mirror));
                Assert.That(cache.Snapshot()[Kind].Hits,Is.EqualTo(1));
                Assert.That(cache.Snapshot()[Kind].Writes,Is.EqualTo(1));

                var key = TextureBlockEncoder.Key(cache,rgba,side,side,linear,format,quality,target);
                cache.StoreBlob(Kind,key,new byte[4]);
                third = Encode();
                Assert.That(cache.Snapshot()[Kind].Rejected,Is.EqualTo(1));
                Assert.That(third.GetRawTextureData(),Is.EqualTo(blocks));
                Assert.That(cache.Snapshot()[Kind].Writes,Is.EqualTo(3));
                uint last = rgba[rgba.Length-1];
                rgba[rgba.Length-1] ^= 1u;
                Assert.That(TextureBlockEncoder.Key(cache,rgba,side,side,linear,format,quality,target),Is.Not.EqualTo(key));
                rgba[rgba.Length-1] = last;
                Assert.That(TextureBlockEncoder.Key(cache,rgba,side,side,!linear,format,quality,target),Is.Not.EqualTo(key));
                Assert.That(TextureBlockEncoder.Key(cache,rgba,side,side,linear,format,quality,BuildTarget.iOS),Is.Not.EqualTo(key));
                Assert.That(TextureBlockEncoder.Key(cache,rgba,side,side,linear,format,TextureCompressionQuality.Best,target),Is.Not.EqualTo(key));
            }
            finally
            {
                if (first != null) Object.DestroyImmediate(first);
                if (second != null) Object.DestroyImmediate(second);
                if (third != null) Object.DestroyImmediate(third);
                cache.Clear();
                if (Directory.Exists(path)) Directory.Delete(path);
            }
        }
    }
}
