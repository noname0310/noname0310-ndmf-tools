using System;
using System.Collections.Generic;
using UnityEngine;
using VRC.SDKBase;

namespace Noname.AvatarTools.Analysis
{
    internal static class NetworkIdDependencies
    {
        // SDK network registration identifies a component for synchronization; it
        // does not consume its simulation outputs. Keep the reference-owner record
        // so moving a surviving network component still requires ID relocation.
        internal static bool IsRegistration(UnityEngine.Object owner, string property, GameObject avatar) =>
            owner is VRC_AvatarDescriptor descriptor && descriptor.gameObject == avatar &&
            property.StartsWith("networkIDs.Array.data[", StringComparison.Ordinal) &&
            property.EndsWith(".gameObject", StringComparison.Ordinal);

        internal static int RemoveUnusedRegistrations(GameObject avatar, ISet<GameObject> changedOwners)
        {
            var entries = avatar.GetComponent<VRC_AvatarDescriptor>()?.NetworkIDCollection;
            if (entries == null || changedOwners.Count == 0) return 0;
            // Never renumber surviving IDs or reinterpret their serialized types.
            // Preserve unrelated registrations, including pre-existing invalid ones,
            // and entries shared with another surviving network component.
            return entries.RemoveAll(entry => entry != null && changedOwners.Contains(entry.gameObject) &&
                (entry.gameObject == null || entry.gameObject.GetComponent<INetworkID>() == null));
        }
    }
}
