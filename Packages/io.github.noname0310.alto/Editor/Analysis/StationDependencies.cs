using System;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Noname.AvatarTools.Analysis
{
    // Avatar stations affect their occupants, not the wearer's Animator. Their
    // controllers remain referenced assets; do not index them as wearer outputs.
    // https://creators.vrchat.com/worlds/components/vrc_station/
    internal static class StationDependencies
    {
        internal static bool IsStation(Component component) =>
            component != null && component.GetType() == typeof(VRCStation);

        // The client adds a BoxCollider only when the station's own GameObject
        // has no Collider. A disabled Collider also suppresses this generation.
        // Keep bindings to this future component without pretending the Station
        // itself owns Collider properties in the animation writer index.
        internal static bool HasGeneratedTarget(Transform target, Type bindingType) =>
            (bindingType == typeof(BoxCollider) || bindingType == typeof(Collider)) &&
            target.GetComponent<Collider>() == null && IsStation(target.GetComponent<VRCStation>());
    }
}
