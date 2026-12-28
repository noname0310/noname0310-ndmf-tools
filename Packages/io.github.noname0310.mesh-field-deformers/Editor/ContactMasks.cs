using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using nadena.dev.ndmf.preview;
#if MFD_MASK_EDITOR
using MaskWindow = net.nekobako.MaskTextureEditor.Editor.Window;
#endif

namespace Noname.AvatarTools.Editor
{
    internal static class MaskIntegration
    {
        private const string Token = "noname.contact-deformation";

        internal static Texture2D Resolve(ContactRegion mask, ComputeContext context)
        {
#if MFD_MASK_EDITOR
            if (context != null && mask.Mask != null)
            {
                var edited = MaskWindow.ObserveTextureFor(context, mask.Mask, mask.Renderer, mask.MaterialSlot, Token);
                if (edited != null)
                    return edited;
            }
#endif
            return mask.Mask;
        }

        internal static void Draw(Rect rect, SerializedProperty region)
        {
#if MFD_MASK_EDITOR
            var prop = region.FindPropertyRelative(nameof(ContactRegion.Mask));
            var texture = prop.objectReferenceValue as Texture2D;
            var renderer = region.FindPropertyRelative(nameof(ContactRegion.Renderer)).objectReferenceValue as Renderer;
            if (renderer == null && region.serializedObject.targetObject is NormalFieldOffset nfo)
                renderer = nfo.GetComponent<SkinnedMeshRenderer>();
            int slot = region.FindPropertyRelative(nameof(ContactRegion.MaterialSlot)).intValue;
            if (texture == null && GUI.Button(rect, "Create Mask"))
            {
                string path = EditorUtility.SaveFilePanelInProject("Create Mask", "Contact Mask", "png",
                                                                   "Save the grayscale mask.");
                if (string.IsNullOrEmpty(path))
                    return;
                var blank = new Texture2D(1024, 1024, TextureFormat.RGBA32, false, true);
                try
                {
                    var pixels = new Color32[1024 * 1024];
                    Array.Fill(pixels, new Color32(0, 0, 0, 255));
                    blank.SetPixels32(pixels);
                    blank.Apply();
                    System.IO.File.WriteAllBytes(path, blank.EncodeToPNG());
                    AssetDatabase.ImportAsset(path);
                    if (AssetImporter.GetAtPath(path) is TextureImporter importer)
                    {
                        importer.sRGBTexture = false;
                        importer.mipmapEnabled = false;
                        importer.textureCompression = TextureImporterCompression.Uncompressed;
                        importer.SaveAndReimport();
                    }
                    prop.objectReferenceValue = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(blank);
                }
            }
            if (texture != null && GUI.Button(rect, "Edit Mask"))
                MaskWindow.TryOpen(texture, renderer, slot, Token);
#endif
        }
    }

    // Both the solver and the Scene guides use the center's local coordinates.
    internal readonly struct ContactVolume
    {
        internal readonly ContactRegionShape Shape;
        internal readonly Vector3 HalfSize;
        internal readonly float HalfSegment, Feather;

        internal ContactVolume(ContactRegion mask)
        {
            Shape = mask.Shape;
            HalfSize = mask.Size * .5f;
            HalfSegment = Shape == ContactRegionShape.Capsule ? Mathf.Max(0, HalfSize.y - HalfSize.x) : 0;
            Feather = Mathf.Max(.000001f, mask.FeatherMm * .001f);
        }

        internal float Weight(Vector3 local)
        {
            float d;
            if (Shape == ContactRegionShape.Box)
            {
                var offset = new Vector3(Mathf.Abs(local.x), Mathf.Abs(local.y), Mathf.Abs(local.z)) - HalfSize;
                d = Vector3.Max(Vector3.zero, offset).magnitude;
            }
            else
            {
                local.y -= Mathf.Clamp(local.y, -HalfSegment, HalfSegment);
                d = local.magnitude - HalfSize.x;
            }
            return Mathf.SmoothStep(1, 0, d / Feather);
        }
    }

    internal sealed class ContactSurface
    {
        internal SurfaceGraph G { get; private set; }

        // Reuse the sampled material properties, pinned vertices and skin
        // directions. Only positions, area and the contact field change.
        internal ContactSurface WithFit(SurfaceGraph fitted)
        {
            var copy = (ContactSurface)MemberwiseClone();
            copy.G = fitted;
            return copy;
        }

        internal ContactSurface WithDirections(Vector3[] directions)
        {
            var copy = (ContactSurface)MemberwiseClone();
            copy.Direction = directions;
            return copy;
        }

        // Garment projection overwrites supporting normals and hem weights.
        // Do not carry either across samples when a previously valid hit disappears.
        internal ContactSurface ForFit()
        {
            var copy = WithDirections((Vector3[])Direction.Clone());
            copy.Edge = (float[])Edge.Clone();
            return copy;
        }

        // An active layer already spent some of its travel on its own fit.
        // Solve |fit + normal * u| <= limit for the remaining inward motion.
        // A fit within the separate pull budget can always stay where it is.
        internal float InwardBound(int vertex, float limit)
        {
            if (G.FitDelta == null)
                return -limit;
            var fit = G.FitDelta[vertex];
            float normal = Vector3.Dot(fit, Direction[vertex]);
            float radius2 = Mathf.Max(limit * limit, fit.sqrMagnitude);
            return Mathf.Min(0, -normal - Mathf.Sqrt(Mathf.Max(0, radius2 - fit.sqrMagnitude + normal * normal)));
        }
        internal readonly SkinnedMeshRenderer Original;
        internal Vector3[] Direction { get; private set; }
        internal readonly Vector3[] Axis;
        internal readonly float[] Softness, Pull, Pressure, Recovery, Pin;
        internal float[] Edge { get; private set; }
        internal readonly ContactBranch[] Branches;
        internal readonly ContactWeights[] Weights;
        internal readonly float[] TrimSupport;
        internal readonly GarmentTrim.Link[] TrimLinks;
        internal float FitPull(int i) => Mathf.Clamp01(Pull[i]) * (TrimSupport?[i] ?? 1);
        internal readonly bool IsInner, IsIntermediate;
        internal readonly float SoftnessScale;
        internal float Flexibility => Mathf.Min(1, SoftnessScale);

        internal ContactSurface(SurfaceGraph g, SkinnedMeshRenderer original, ContactRig rig, ContactDeformation c,
                                bool inner, ComputeContext context, List<ContactRegion> overrides = null)
        {
            G = g;
            Original = original;
            Branches = rig?.BoneField?.Sample(g, original);
            Weights = rig?.BoneField?.Weights(g, original);
            IsInner = inner;
            IsIntermediate = inner && c.LayerOf(original) > 0;
            SoftnessScale = inner ? c.GetSoftnessScale(original) : 1;
            Direction = new Vector3[g.Count];
            Axis = new Vector3[g.Count];
            float[] Ones()
            {
                var a = new float[g.Count];
                Array.Fill(a, 1f);
                return a;
            }
            Softness = Ones();
            Pull = Ones();
            Pressure = Ones();
            Recovery = Ones();
            Edge = new float[g.Count];
            Pin = new float[g.Count];
            if (inner)
                rig.Apply(g, original, Softness, Direction, Axis);
            if (rig != null && c.RelaxPhysBoneTrim && (!inner || IsIntermediate))
            {
                TrimSupport = rig.TrimSupport(g, original);
                if (TrimSupport != null)
                {
                    TrimLinks = GarmentTrim.Bind(g, TrimSupport, !inner);
                    g.Scatter(TrimSupport);
                    // Apply authored masks afterwards. A loose region remains
                    // a collision surface even when it generates no pressure.
                    Array.Copy(TrimSupport, Pressure, g.Count);
                }
            }
            foreach (var m in overrides ?? c.Masks)
            {
                if (m == null || (m.Renderer != null && m.Renderer != original))
                    continue;
                var data = overrides != null && m.Control == ContactControl.Softness
                               ? Pull
                               : m.Control switch { ContactControl.Softness => Softness,
                                                    ContactControl.Pin => Pin,
                                                    ContactControl.Edge => Edge,
                                                    ContactControl.Pressure => Pressure,
                                                    ContactControl.Recovery => Recovery,
                                                    _ => Pull };
                void Apply(int v, float x)
                {
                    if (m.Invert)
                        x = 1 - x;
                    float next = m.Operation switch { ContactOperation.Set => m.Value,
                                                      ContactOperation.Multiply => m.Value * data[v],
                                                      _ => m.Value + data[v] };
                    data[v] = Mathf.Clamp01(Mathf.Lerp(data[v], next, x));
                }
                if (m.Shape == ContactRegionShape.Texture)
                {
                    var texture = MaskIntegration.Resolve(m, context);
                    if (texture == null || m.MaterialSlot < 0 || m.MaterialSlot >= g.Mesh.subMeshCount)
                        continue;
                    var uv = g.Mesh.uv;
                    if (uv.Length != g.Count)
                        throw new InvalidOperationException($"The texture mask on {original.name} requires UV0.");
                    Texture2D readable = null;
                    try
                    {
                        if (!texture.isReadable)
                            texture = readable = Readback(texture);
                        var visited = new bool[g.Count];
                        foreach (int v in g.Mesh.GetTriangles(m.MaterialSlot))
                        {
                            if (visited[v])
                                continue;
                            visited[v] = true;
                            Apply(v, texture.GetPixelBilinear(uv[v].x, uv[v].y)[(int)m.Channel]);
                        }
                    }
                    finally
                    {
                        if (readable != null)
                            UnityEngine.Object.DestroyImmediate(readable);
                    }
                }
                else if (m.Center != null)
                {
                    var inv = m.Center.worldToLocalMatrix;
                    var volume = new ContactVolume(m);
                    for (int i = 0; i < g.Count; i++)
                        Apply(i, volume.Weight(inv.MultiplyPoint3x4(g.P[i])));
                }
            }
            // Consolidate UV duplicates before solving, including pins on either side of a seam.
            var n = new int[g.Count];
            for (int i = 0; i < g.Count; i++)
            {
                int r = g.Rep[i];
                n[r]++;
                if (r == i)
                    continue;
                Pin[r] = Mathf.Max(Pin[r], Pin[i]);
                Edge[r] = Mathf.Max(Edge[r], Edge[i]);
                Softness[r] += Softness[i];
                Pull[r] += Pull[i];
                Pressure[r] += Pressure[i];
                Recovery[r] += Recovery[i];
                Direction[r] += Direction[i];
            }
            for (int i = 0; i < g.Count; i++)
                if (n[i] > 0)
                {
                    Softness[i] = Mathf.Clamp01(Softness[i] / n[i] * SoftnessScale);
                    if (SoftnessScale == 0)
                        Pin[i] = 1;
                    Pull[i] /= n[i];
                    Pressure[i] /= n[i];
                    Recovery[i] /= n[i];
                    Direction[i] = Direction[i].sqrMagnitude < 1e-8f ? g.N[i] : Direction[i].normalized;
                }
            if (IsIntermediate)
                g.StabilizeFoldDirections(Direction);
            g.Scatter(Direction);
            g.Scatter(Softness);
            g.Scatter(Pin);
            g.Scatter(Pressure);
            g.Scatter(Pull);
            g.Scatter(Recovery);
            g.Scatter(Edge);
        }

        private static Texture2D Readback(Texture2D source)
        {
            var saved = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGB32,
                                                RenderTextureReadWrite.Linear);
            var copy =
                new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false, true) { wrapMode = source.wrapMode };
            try
            {
                Graphics.Blit(source, rt);
                RenderTexture.active = rt;
                copy.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                copy.Apply();
                return copy;
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(copy);
                throw;
            }
            finally
            {
                RenderTexture.active = saved;
                RenderTexture.ReleaseTemporary(rt);
            }
        }
    }
}
