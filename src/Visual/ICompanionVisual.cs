using UnityEngine;

namespace PeakCompanion.Visual
{
    public interface ICompanionVisual
    {
        string ModeId { get; }
        bool IsBuilt { get; }
        Transform Root { get; }

        bool Build(Transform parent, float scale);
        void Tick(float deltaTime, Vector3 velocity, Camera mainCamera);
        void SetExpression(string expression);
        void Dispose();
    }

    public interface IGlbModelImporter
    {
        bool TryLoadGlb(string filePath, Transform parent, out GameObject loadedRoot, out string error);
        bool TryLoadGlbBytes(byte[] fileBytes, string displayName, Transform parent, out GameObject loadedRoot, out string error);
    }
}
