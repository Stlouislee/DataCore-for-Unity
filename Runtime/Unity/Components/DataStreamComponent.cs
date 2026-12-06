using System;
using System.Collections.Generic;
using AroAro.DataCore.Model;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Streaming;
using UnityEngine;
using UnityEngine.Events;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// A live stream in the scene (SPEC §14.3 <c>DataStreamComponent</c>, §10): game, app or simulation
    /// events go in with <see cref="Publish(IDictionary{string, object})"/>; the stream applies them at
    /// its compute cadence and announces consistent states on the main thread at the presentation
    /// cadence (<see cref="onPublished"/>), independent of the frame rate and the event rate.
    /// </summary>
    [AddComponentMenu("DataCore/Data Stream")]
    public sealed class DataStreamComponent : DataCoreBehaviour
    {
        [Serializable] public sealed class FieldSpec { public string name; public string type = "float64"; }
        [Serializable] public sealed class PublishedEvent : UnityEvent<long> { }

        [SerializeField] private string streamName;
        [SerializeField] private List<FieldSpec> fields = new List<FieldSpec>();
        [SerializeField, Tooltip("Upsert by this field (state per entity); empty: append events.")] private string keyField;
        [SerializeField] private string eventTimeField;
        [SerializeField] private OverflowPolicy overflow = OverflowPolicy.KeepAll;
        [SerializeField, Min(1)] private int capacity = 10000;
        [SerializeField, Min(0)] private float computeSeconds = 0.05f;
        [SerializeField, Min(0)] private float publishSeconds = 0.1f;
        [SerializeField, Min(0)] private float retentionSeconds;

        /// <summary>Raised on the main thread with the published table version.</summary>
        public PublishedEvent onPublished = new PublishedEvent();

        public DataStream Stream { get; private set; }
        public string StreamName => string.IsNullOrEmpty(streamName) ? name : streamName;

        /// <summary>Creates the stream from code instead of the inspector fields.</summary>
        public DataStream Create(Schema schema, StreamOptions options)
        {
            var ctx = RequireContext();
            Stream = ctx.Streams.TryGet(StreamName, out var s) ? s : ctx.Streams.Create(StreamName, schema, options);
            Stream.Published += OnPublished;
            return Stream;
        }

        private void OnEnable()
        {
            if (Stream != null || fields.Count == 0 || Context == null) return;
            var b = Schema.Builder();
            foreach (var f in fields) b.Add(f.name, DataType.Parse(f.type));
            Create(b.Build(), new StreamOptions
            {
                KeyField = string.IsNullOrEmpty(keyField) ? null : keyField,
                EventTimeField = string.IsNullOrEmpty(eventTimeField) ? null : eventTimeField,
                Overflow = overflow, Capacity = capacity,
                ComputeInterval = TimeSpan.FromSeconds(computeSeconds), PublishInterval = TimeSpan.FromSeconds(publishSeconds),
                Retention = retentionSeconds > 0 ? TimeSpan.FromSeconds(retentionSeconds) : (TimeSpan?)null
            });
        }

        private void OnDestroy()
        {
            if (Stream != null) Stream.Published -= OnPublished;
        }

        private void OnPublished(StreamSnapshot s) => DataCoreFrameLoop.Post(() => { if (this) onPublished.Invoke(s.Version); });

        /// <summary>Sends an event into the stream (any thread). False when refused under backpressure.</summary>
        public bool Publish(IDictionary<string, object> record) => Stream != null && Stream.TryAppend(record);

        public bool Publish(params (string Field, object Value)[] values)
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (f, v) in values) d[f] = v;
            return Publish(d);
        }
    }
}
