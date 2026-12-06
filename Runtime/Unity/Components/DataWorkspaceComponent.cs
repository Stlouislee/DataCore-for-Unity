using System;
using AroAro.DataCore.Model;
using AroAro.DataCore.Workspaces;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Puts part of the scene in a workspace (SPEC §14.3 <c>DataWorkspaceComponent</c>, §11):
    /// every DataCore component below it reads and writes the workspace instead of the main data,
    /// so a "what-if" panel or a second analysis can run side by side without touching the
    /// original. Nested workspace components fork from the one above them.
    /// </summary>
    [AddComponentMenu("DataCore/Data Workspace")]
    public sealed class DataWorkspaceComponent : DataCoreBehaviour
    {
        [SerializeField, Tooltip("Workspace name; an existing workspace of this name is used.")] private string workspaceName;
        [SerializeField, Tooltip("Fork the base when the workspace does not exist yet.")] private bool forkIfMissing = true;
        [SerializeField, Tooltip("Remove the workspace when this component is destroyed (otherwise it stays for other sessions and saving).")] private bool removeOnDestroy;

        private Workspace _workspace;
        private bool _createdHere;

        public string WorkspaceName { get => string.IsNullOrEmpty(workspaceName) ? name : workspaceName; set { workspaceName = value; _workspace = null; } }

        /// <summary>This component's own data is the workspace too.</summary>
        public override DataContext Context => WorkspaceContext;

        /// <summary>The workspace (resolved or forked on first use); null without a base context.</summary>
        public Workspace Workspace
        {
            get
            {
                if (_workspace != null && !_workspace.IsDisposed) return _workspace;
                var parent = WorkspaceAbove(this)?.Workspace;
                var root = parent != null ? RootOf(parent) : BaseContext;     // workspaces are registered with the root context
                if (root == null || root.IsDisposed) return null;
                if (root.Workspaces.TryGet(WorkspaceName, out var w)) return _workspace = w;
                if (!forkIfMissing) return null;
                _createdHere = true;
                return _workspace = root.Workspaces.Fork(WorkspaceName, parent);
            }
        }

        private static DataContext RootOf(Workspace w)
        {
            while (w.Parent != null) w = w.Parent;
            return w.BaseContext;
        }

        public DataContext WorkspaceContext => Workspace?.Context;

        public Checkpoint Checkpoint(string checkpoint, string note = null) => Workspace.Checkpoint(checkpoint, note);
        public void Rollback(string checkpoint) => Workspace.Rollback(checkpoint);
        public WorkspaceDiff CompareToBase() => Workspace.CompareToBase();
        public MergeResult MergeIntoBase(ConflictPolicy policy = ConflictPolicy.Fail) => Workspace.MergeIntoBase(new MergeOptions { Policy = policy });

        private void OnDestroy()
        {
            if (removeOnDestroy && _createdHere && _workspace != null && !_workspace.IsDisposed)   // only one this component created
            {
                var root = RootOf(_workspace);
                if (!root.IsDisposed) root.Workspaces.Remove(_workspace.Name);
            }
            _workspace = null;
        }
    }
}
