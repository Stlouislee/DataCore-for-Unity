using AroAro.DataCore.UnityIntegration;
using UnityEngine;

namespace AroAro.DataCore.Tests
{
    /// <summary>Test asset that references a DataAsset (build content that uses it).</summary>
    public sealed class DataAssetHolder : ScriptableObject
    {
        public DataAsset data;
    }
}
