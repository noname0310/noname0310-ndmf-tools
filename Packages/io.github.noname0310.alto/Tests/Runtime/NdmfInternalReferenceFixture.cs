using nadena.dev.ndmf.runtime;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    // Models the public marker contract without relying on NDMF's private fields.
    // Production components must not use this marker to bypass runtime analysis.
    [NDMFInternal]
    public sealed class NdmfInternalReferenceFixture : MonoBehaviour
    {
        public Object Reference;
    }
}
