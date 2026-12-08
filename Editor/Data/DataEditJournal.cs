using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>The object Unity's undo system records for <see cref="DataEdits"/>: <see cref="step"/> says which data edits are applied.</summary>
    internal sealed class DataEditJournal : ScriptableObject
    {
        public int step;
    }
}
