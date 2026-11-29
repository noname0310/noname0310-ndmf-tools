using Anatawa12.AvatarOptimizer.API;
using UnityEngine;

namespace Noname.AvatarTools.MeshReduction
{
    [ComponentInformation(typeof(ALTOMeshReduction))]
    internal sealed class MeshReductionInformation : ComponentInformation<ALTOMeshReduction>
    {
        protected override void CollectDependency(ALTOMeshReduction component, ComponentDependencyCollector collector)
        {
            var descriptor = component.FindDescriptor();
            if (descriptor != null) collector.AddDependency(descriptor.transform, component).EvenIfDependantDisabled();
            // AAO's replacement mapping identifies whole renderers, not the original
            // triangle regions. Keep distinct reduction policies separate until the
            // reducer has consumed them. ALTO can assemble them afterwards.
            // A selection is not a runtime consumer: an unreachable/disabled renderer
            // must still be collectible rather than retained by this temporary boundary.
            foreach (var renderer in component.BuildMergeBoundaries)
                if (renderer != null)
                    collector.AddDependency(component, renderer).EvenIfDependantDisabled().OnlyIfTargetCanBeEnable();
        }

        protected override void ApplySpecialMapping(ALTOMeshReduction component, MappingSource mappingSource)
        {
            for (int i = 0; i < component.BuildInputRenderers.Length; i++)
            {
                var renderer = component.BuildInputRenderers[i];
                // AAO may have destroyed the source Unity object, but its instance identity still maps to the result.
                if (!ReferenceEquals(renderer, null))
                    component.BuildInputRenderers[i] = mappingSource.GetMappedComponent(renderer).MappedComponent;
            }
        }
    }
}
