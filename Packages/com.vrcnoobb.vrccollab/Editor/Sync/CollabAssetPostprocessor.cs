using UnityEditor;
using VRCCollab.Editor.Core;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// Detects locally added, updated, or deleted avatar assets and notifies CollabSession
    /// so textures, FBXs, animations, and prefabs sync live across collaborators.
    /// </summary>
    public sealed class CollabAssetPostprocessor : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(
            string[] importedAssets,
            string[] deletedAssets,
            string[] movedAssets,
            string[] movedFromAssetPaths)
        {
            if (EchoGuard.IsApplyingRemote) return;
            var session = CollabSession.Instance;
            if (session == null || !session.IsConnected || session.IsPausedForPlayOrBuild) return;

            session.OnLocalAssetsPostprocessed(importedAssets, deletedAssets);
        }
    }
}
