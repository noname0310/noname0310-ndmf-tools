using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.preview;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    // One set per observation context. Many renderers can share an armature.
    // ObservePath visits the leaf first, so a known ancestor ends the walk.
    internal sealed class PreviewObservations
    {
        private readonly ComputeContext context;
        private readonly HashSet<Transform> visited = new();
        private readonly HashSet<Mesh> meshes = new();

        internal PreviewObservations(ComputeContext context) => this.context = context;

        internal void Transform(Transform t)
        {
            if (t == null || visited.Contains(t))
                return;
            foreach (var ancestor in context.ObservePath(t))
            {
                if (!visited.Add(ancestor))
                    break;
                context.Observe(ancestor, a => a.localToWorldMatrix, PreviewInputs.SamePose);
                context.Observe(ancestor.gameObject, o => (o.activeSelf, o.tag));
            }
        }

        internal void Renderer(SMR renderer, bool observeMesh = true)
        {
            var mesh = context.Observe(renderer, r => r.sharedMesh);
            if (observeMesh && mesh != null && meshes.Add(mesh))
                context.Observe(mesh);
            Transform(renderer.transform);
            Transform(context.Observe(renderer, r => r.rootBone));
            var bones = context.Observe(renderer, r => r.bones, (a, b) => a.SequenceEqual(b));
            foreach (var bone in bones)
                Transform(bone);
        }

        internal void Masks(IEnumerable<ContactRegion> masks)
        {
            foreach (var mask in masks)
            {
                if (mask == null)
                    continue;
                Transform(mask.Center);
                if (mask.Mask != null)
                    context.Observe(mask.Mask);
            }
        }
    }

    // New NDMF generations overlap the currently displayed one. Resources
    // belong to the nodes using them, never to a particular setup proxy.
    internal abstract class PreviewResource
    {
        private int owners;

        internal void Retain() => owners++;

        internal void Release()
        {
            if (owners <= 0)
                throw new InvalidOperationException("Unbalanced preview resource release.");
            if (--owners == 0)
                Destroy();
        }

        protected abstract void Destroy();
    }
}
