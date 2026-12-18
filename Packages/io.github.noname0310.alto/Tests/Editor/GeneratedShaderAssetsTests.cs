using System;
using nadena.dev.ndmf.runtime;
using Noname.AvatarTools.Build;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed class GeneratedShaderAssetsTests
    {
        private string folder;
        private string guid;
        private Shader shader;
        private Material material;

        [SetUp]
        public void SetUp()
        {
            guid = Guid.NewGuid().ToString("N");
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "ShaderCacheTest" + guid));
            CreateShader();
        }

        private void CreateShader()
        {
            shader = ShaderUtil.CreateShaderAsset("Shader \"Hidden/ALTO/Tests/" + guid +
                "\" { SubShader { Pass { Name \"TEST\" Color(1,0,0,1) } } }", true);
            material = new Material(shader);
        }

        [TearDown]
        public void TearDown()
        {
            GeneratedShaderAssets.SaveGuard.Clear();
            if (material != null) Object.DestroyImmediate(material);
            if (shader != null && !EditorUtility.IsPersistent(shader)) Object.DestroyImmediate(shader);
            if (folder == "Assets/ShaderCacheTest" + guid) AssetDatabase.DeleteAsset(folder);
        }

        [Test]
        public void RecreatedMainAssetRetainsBothIdentifiersAndLiveReferences()
        {
            long previous = 0;
            for (int i = 0; i < 2; i++)
            {
                if (i > 0) CreateShader();
                Assert.IsTrue(GeneratedShaderAssets.TrySave(shader, folder, guid));
                string path = AssetDatabase.GetAssetPath(shader);
                Assert.AreEqual(shader, material.shader);
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(shader, out var id, out long local));
                Assert.AreEqual(guid, id);
                if (i > 0) Assert.AreEqual(previous, local);
                previous = local;
                AssetDatabase.SaveAssetIfDirty(shader);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                Assert.AreEqual(shader, AssetDatabase.LoadMainAssetAtPath(path));
                Assert.AreEqual(shader, material.shader);
                Object.DestroyImmediate(material);
                Assert.IsTrue(AssetDatabase.DeleteAsset(path));
            }
        }

        [Test]
        public void OtherAvatarKeepsItsOwnShaderAndAnotherStableId()
        {
            Assert.AreEqual(guid, GeneratedShaderAssets.ForOutputFolder(folder, guid));
            Assert.IsTrue(GeneratedShaderAssets.TrySave(shader, folder, guid));
            var second = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(folder, "AnotherAvatar"));
            string other = GeneratedShaderAssets.ForOutputFolder(second, guid);
            Assert.AreNotEqual(guid, other);
            Assert.AreEqual(guid, GeneratedShaderAssets.ForOutputFolder(folder, guid));
            var copy = ShaderUtil.CreateShaderAsset("Shader \"Hidden/ALTO/Other/" + guid +
                "\" { SubShader { Pass { Color(0,1,0,1) } } }", true);
            try
            {
                Assert.IsTrue(GeneratedShaderAssets.TrySave(copy, second, other));
                Assert.AreEqual(other, GeneratedShaderAssets.ForOutputFolder(second, guid));
                Assert.IsTrue(AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(copy)));
                Assert.AreEqual(other, GeneratedShaderAssets.ForOutputFolder(second, guid));
                Assert.AreEqual(shader, AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GetAssetPath(shader)));
            }
            finally { if (copy != null && !EditorUtility.IsPersistent(copy)) Object.DestroyImmediate(copy); }
        }

        [Test]
        public void BatchFlushesOnlyItsOwnDirtyOutputsAndAllowsLaterEdits()
        {
            string id = Guid.NewGuid().ToString("N");
            var second = ShaderUtil.CreateShaderAsset("Shader \"Hidden/ALTO/Batch/" + id +
                "\" { SubShader { Pass { Color(0,1,0,1) } } Fallback \"Diffuse\" }", true);
            try
            {
                var batch = new GeneratedShaderAssets();
                Assert.IsTrue(GeneratedShaderAssets.TrySave(shader, folder, guid));
                batch.Track(shader);
                Assert.IsTrue(GeneratedShaderAssets.TrySave(second, folder, id));
                batch.Track(second);
                var other = new AnimationClip { name = "Unrelated" };
                string unrelated = folder + "/Other.asset";
                AssetDatabase.CreateAsset(other, unrelated);
                EditorUtility.SetDirty(other);
                EditorUtility.SetDirty(shader);
                EditorUtility.SetDirty(second);
                batch.Dispose();
                Assert.IsTrue(EditorUtility.IsDirty(other));
                string[] inputs = { AssetDatabase.GetAssetPath(shader), unrelated, AssetDatabase.GetAssetPath(second) };
                CollectionAssert.Contains(GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(inputs), unrelated);
                EditorUtility.SetDirty(second);
                EditorUtility.SetDirty(shader);
                batch.Dispose();
                Assert.AreSame(inputs, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(inputs));
            }
            finally { if (second != null && !EditorUtility.IsPersistent(second)) Object.DestroyImmediate(second); }
        }

        [Test]
        public void DiscardedOutputDoesNotCaptureAReplacement()
        {
            var batch = new GeneratedShaderAssets();
            Assert.IsTrue(GeneratedShaderAssets.TrySave(shader, folder, guid));
            batch.Track(shader);
            string path = AssetDatabase.GetAssetPath(shader);
            Assert.IsTrue(AssetDatabase.DeleteAsset(path));
            var replacement = new AnimationClip();
            AssetDatabase.CreateAsset(replacement, path);
            EditorUtility.SetDirty(replacement);
            batch.Dispose();
            Assert.IsTrue(EditorUtility.IsDirty(replacement));
            string[] inputs = { path };
            Assert.AreSame(inputs, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(inputs));
        }

        private string RecordShader()
        {
            Assert.IsTrue(GeneratedShaderAssets.TrySave(shader, folder, guid));
            string path = AssetDatabase.GetAssetPath(shader);
            // Not every Unity version dirties a shader after import. Simulate
            // the fallback resolution mark on the newly saved asset.
            EditorUtility.SetDirty(shader);
            GeneratedShaderAssets.SaveGuard.RecordSaved(shader, path);
            return path;
        }

        private string[] RecordOverlappingSaves()
        {
            string previousId = Guid.NewGuid().ToString("N");
            var previous = ShaderUtil.CreateShaderAsset("Shader \"Hidden/ALTO/Tests/" + previousId +
                "\" { SubShader { Pass {} } }", true);
            try
            {
                string sibling = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(folder, "PreviousAvatar"));
                Assert.IsTrue(GeneratedShaderAssets.TrySave(previous, sibling, previousId));
                string[] paths = { AssetDatabase.GetAssetPath(previous), RecordShader() };
                CollectionAssert.AreEqual(new[] { paths[0] }, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(paths));
                return paths;
            }
            finally { if (previous != null && !EditorUtility.IsPersistent(previous)) Object.DestroyImmediate(previous); }
        }

        [Test]
        public void PriorShaderSaveMayDirtyUnchangedSiblingOnlyForThatRound()
        {
            var paths = RecordOverlappingSaves();
            for (int i = 0; i < 3; ++i)
            {
                EditorUtility.SetDirty(shader);
                CollectionAssert.AreEqual(new[] { paths[0] }, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(paths));
            }
            var onlyCurrent = new[] { paths[1] };
            EditorUtility.SetDirty(shader);
            Assert.IsEmpty(GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(onlyCurrent));
            EditorUtility.SetDirty(shader);
            Assert.AreSame(onlyCurrent, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(onlyCurrent));
        }

        [Test]
        public void SiblingSaveDoesNotHideShaderMetadataEdits()
        {
            var paths = RecordOverlappingSaves();
            shader.hideFlags ^= HideFlags.HideInInspector;
            EditorUtility.SetDirty(shader);
            Assert.AreSame(paths, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(paths));
        }

        private string ShaderSource(string intensity, string cull = "Back") =>
            "Shader \"Hidden/ALTO/Tests/" + guid + "\" { SubShader { Pass { Cull " + cull +
            "\nCGPROGRAM\n#pragma vertex vert\n#pragma fragment frag\n" +
            "float4 vert(float4 p : POSITION) : SV_POSITION { return p; }\n" +
            "float4 frag() : SV_Target { return float4(" + intensity + ",0,0,1); }\nENDCG\n} } }";

        [TestCase("1", "Off")]
        [TestCase("0.5", "Back")]
        public void SiblingSaveDoesNotHidePassOrProgramEdits(string intensity, string cull)
        {
            ShaderUtil.UpdateShaderAsset(shader, ShaderSource("1"), true);
            var paths = RecordOverlappingSaves();
            ShaderUtil.UpdateShaderAsset(shader, ShaderSource(intensity, cull), true);
            EditorUtility.SetDirty(shader);
            Assert.AreSame(paths, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(paths));
            AssetDatabase.SaveAssetIfDirty(shader);
            Assert.AreSame(paths, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(paths));
        }

        [Test]
        public void SiblingSaveDoesNotHideAddedSubAssets()
        {
            var paths = RecordOverlappingSaves();
            var clip = new AnimationClip { name = "Added" };
            AssetDatabase.AddObjectToAsset(clip, shader);
            Assert.AreSame(paths, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(paths));
        }

        [Test]
        public void RepeatedSavesOnlySkipUnchangedOutputWithinCurrentBatch()
        {
            string path = RecordShader();
            string[] input = { folder + "/Before.asset", path, path + ".meta", folder + "/After.asset" };
            for (int i = 0; i < 8; ++i)
                CollectionAssert.AreEqual(new[] { input[0], input[2], input[3] },
                    GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(input));
            GeneratedShaderAssets.SaveGuard.Clear();
            Assert.AreSame(input, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(input));
        }

        [Test]
        public void SubsequentEditAllowsOrdinarySaveAndDisarmsGuard()
        {
            string[] input = { RecordShader() };
            Assert.IsEmpty(GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(input));
            EditorUtility.SetDirty(shader);
            Assert.AreSame(input, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(input));
            AssetDatabase.SaveAssetIfDirty(shader);
            Assert.AreSame(input, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(input));
        }

        [Test]
        public void NewSubAssetMustNotBeSkipped()
        {
            string[] input = { RecordShader() };
            var clip = new AnimationClip { name = "Added" };
            AssetDatabase.AddObjectToAsset(clip, shader);
            Assert.AreSame(input, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(input));
            AssetDatabase.SaveAssets();
            CollectionAssert.Contains(AssetDatabase.LoadAllAssetsAtPath(input[0]), clip);
        }

        [Test]
        public void AnotherFileAtFormerPathIsNeverSuppressed()
        {
            string[] input = { RecordShader() };
            Assert.IsTrue(AssetDatabase.DeleteAsset(input[0]));
            AssetDatabase.CreateAsset(new AnimationClip(), input[0]);
            Assert.AreSame(input, GeneratedShaderAssets.SaveGuard.OnWillSaveAssets(input));
        }

        [Test]
        public void OccupiedPathAndLiveGuidAreNeverOverwritten()
        {
            string path = folder + "/ALTO-" + guid + ".asset";
            var other = ScriptableObject.CreateInstance<SubAssetContainer>();
            AssetDatabase.CreateAsset(other, path);
            Assert.IsFalse(GeneratedShaderAssets.TrySave(shader, folder, guid));
            Assert.AreEqual(other, AssetDatabase.LoadMainAssetAtPath(path));
            string occupied = AssetDatabase.AssetPathToGUID(path);
            Assert.IsFalse(GeneratedShaderAssets.TrySave(shader, folder, occupied));
            Assert.AreEqual(other, AssetDatabase.LoadMainAssetAtPath(path));
            Assert.IsFalse(EditorUtility.IsPersistent(shader));
        }
    }
}
