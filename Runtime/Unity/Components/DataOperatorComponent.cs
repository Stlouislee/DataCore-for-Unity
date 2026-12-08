using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;
using UnityEngine;
using UnityEngine.Events;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Runs a data operator from the scene (SPEC §14.3 <c>DataOperatorComponent</c>): inputs from
    /// datasets or views, parameters as JSON, progress and completion on the main thread, and
    /// optionally the result saved as a dataset that views and bindings can use.
    /// </summary>
    [AddComponentMenu("DataCore/Data Operator")]
    public sealed class DataOperatorComponent : DataCoreBehaviour
    {
        [Serializable] public sealed class PortInput { public string port; public string dataset; }
        [Serializable] public sealed class ProgressEvent : UnityEvent<float> { }
        [Serializable] public sealed class ErrorEvent : UnityEvent<string> { }

        [SerializeField] private string operatorName;
        [SerializeField] private List<PortInput> inputs = new List<PortInput>();
        [SerializeField, TextArea(2, 8), Tooltip("Parameters as a JSON object, e.g. {\"damping\": 0.85}")] private string parametersJson = "{}";
        [SerializeField, Tooltip("Save this output port as a dataset; empty: do not save.")] private string outputPort;
        [SerializeField] private string outputDataset;
        [SerializeField, Tooltip("Replace the output dataset if it exists.")] private bool replaceOutput = true;
        [SerializeField] private bool runOnStart;
        [SerializeField] private int seed;

        public ProgressEvent onProgress = new ProgressEvent();
        public UnityEvent onCompleted = new UnityEvent();
        public ErrorEvent onFailed = new ErrorEvent();

        public DataJob Job { get; private set; }
        public float Progress { get; private set; }

        /// <summary>Raised on the main thread when a run finishes successfully.</summary>
        public event Action<OperatorResult> Completed;

        public void Configure(string op, IDictionary<string, string> portDatasets, string parameters = "{}", string saveOutputPort = null, string saveAs = null)
        {
            operatorName = op;
            inputs = portDatasets.Select(kv => new PortInput { port = kv.Key, dataset = kv.Value }).ToList();
            parametersJson = parameters ?? "{}";
            outputPort = saveOutputPort;
            outputDataset = saveAs;
        }

        private void Start() { if (runOnStart && !WaitForContent(() => Run())) Run(); }   // runs on the loaded content
        private void OnDisable() => Job?.Cancel();

        /// <summary>Starts a run (cancelling a previous one). Validation errors are reported through <see cref="onFailed"/>.</summary>
        public DataJob Run()
        {
            Job?.Cancel();
            try
            {
                var ctx = RequireContext();
                var op = ctx.Operators[operatorName];
                var parameters = new Dictionary<string, object>(StringComparer.Ordinal);
                var json = JsonNode.Parse(string.IsNullOrWhiteSpace(parametersJson) ? "{}" : parametersJson);
                foreach (var m in json.Members)
                {
                    var decl = op.Descriptor.Parameters.FirstOrDefault(p => p.Name == m.Key)
                        ?? throw new OperatorException($"Operator '{operatorName}' has no parameter '{m.Key}'.");
                    parameters[m.Key] = m.Value.IsNull ? null : DataValues.FromJson(m.Value, decl.Type, ctx.Types);
                }
                var ins = inputs.Where(i => !string.IsNullOrEmpty(i.port)).ToDictionary(i => i.port, i => OperatorInput.FromDataset(i.dataset));
                var job = ctx.Jobs.Run(operatorName, ins, parameters, new ExecutionOptions { Seed = seed == 0 ? (int?)null : seed });
                Job = job;
                Progress = 0;
                job.Changed += j => DataCoreFrameLoop.Post(() => OnJobChanged(j));
                if (job.Status == JobStatus.Succeeded || job.Status == JobStatus.Failed || job.Status == JobStatus.Cancelled) DataCoreFrameLoop.Post(() => OnJobChanged(job));
                return job;
            }
            catch (Exception ex) when (ex is DataCoreException || ex is FormatException || ex is InvalidOperationException)
            {
                onFailed.Invoke(ex.Message);
                return null;
            }
        }

        private void OnJobChanged(DataJob j)
        {
            if (!this || j != Job) return;
            Progress = (float)j.Progress;
            onProgress.Invoke(Progress);
            if (ReferenceEquals(j, _reportedJob)) return; // completion is reported once
            switch (j.Status)
            {
                case JobStatus.Succeeded:
                    MarkReported(j);
                    try
                    {
                        if (!string.IsNullOrEmpty(outputDataset))
                        {
                            var ctx = Context;
                            string port = string.IsNullOrEmpty(outputPort) ? j.Result.Outputs.First(o => o.Value.Kind == PortKind.Table).Key : outputPort;
                            if (replaceOutput && ctx.Datasets.Contains(outputDataset))
                            {
                                // Build the new table first; the old one is replaced only once that succeeded.
                                string temp = outputDataset + "~" + Guid.NewGuid().ToString("N").Substring(0, 8);
                                var fresh = ctx.Jobs.Materialize(j.Result, port, temp, $"Output '{port}' of {operatorName}");
                                ctx.Datasets.Drop(outputDataset);
                                fresh.Rename(outputDataset);
                            }
                            else ctx.Jobs.Materialize(j.Result, port, outputDataset, $"Output '{port}' of {operatorName}");
                        }
                    }
                    catch (Exception ex) when (ex is DataCoreException || ex is InvalidOperationException) { onFailed.Invoke(ex.Message); return; }
                    onCompleted.Invoke();
                    Completed?.Invoke(j.Result);
                    break;
                case JobStatus.Failed:
                case JobStatus.Cancelled:
                    MarkReported(j);
                    onFailed.Invoke(j.Error?.Message ?? j.Status.ToString());
                    break;
            }
        }

        private DataJob _reportedJob;
        private void MarkReported(DataJob j) => _reportedJob = j;
    }
}
