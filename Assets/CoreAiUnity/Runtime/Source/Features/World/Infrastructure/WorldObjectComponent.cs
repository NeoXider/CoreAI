using UnityEngine;

namespace CoreAI.Infrastructure.World
{
    [AddComponentMenu(menuName: "")]
    public sealed class WorldObjectComponent : MonoBehaviour
    {
        internal bool PendingDestroy { get; set; }
        public string persistentId;
        public string prefabKey;
    }
}
