using System;
using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Model
{
    /// <summary>Extension points of SPEC §20.</summary>
    public static class ExtensionPoints
    {
        public const string Connector = "connector";
        public const string DataModel = "data-model";
        public const string DataType = "data-type";
        public const string Operator = "operator";
        public const string QueryOperator = "query-operator";
        public const string Execution = "execution";
        public const string Storage = "storage";
        public const string Format = "format";
        public const string Profiler = "profiler";
        public const string Validator = "validator";
        public const string Binding = "binding";
        public const string Sync = "sync";
        public const string Policy = "policy";
        public const string Transport = "transport";
        public const string SampleDataset = "sample-dataset";
    }

    /// <summary>
    /// Self-description every extension provides (SPEC §20): name, version, input/output
    /// schemas, dependencies, capabilities and supported platforms.
    /// </summary>
    public sealed class ExtensionDescriptor
    {
        public ExtensionDescriptor(string point, string name, string version, string description = null,
            IEnumerable<string> capabilities = null, IEnumerable<string> platforms = null, IEnumerable<string> dependencies = null,
            Schema inputSchema = null, Schema outputSchema = null)
        {
            Point = point ?? throw new ArgumentNullException(nameof(point));
            Name = string.IsNullOrEmpty(name) ? throw new ArgumentException("An extension needs a name.", nameof(name)) : name;
            Version = string.IsNullOrEmpty(version) ? throw new ArgumentException("An extension needs a version.", nameof(version)) : version;
            Description = description;
            Capabilities = (capabilities ?? Enumerable.Empty<string>()).ToArray();
            Platforms = (platforms ?? new[] { "any" }).ToArray();
            Dependencies = (dependencies ?? Enumerable.Empty<string>()).ToArray();
            InputSchema = inputSchema;
            OutputSchema = outputSchema;
        }

        /// <summary>Extension point, one of <see cref="ExtensionPoints"/>.</summary>
        public string Point { get; }
        public string Name { get; }
        public string Version { get; }
        public string Description { get; }
        public IReadOnlyList<string> Capabilities { get; }

        /// <summary>Platforms it runs on (<c>any</c>, <c>desktop</c>, <c>android</c>, <c>ios</c>, <c>webgl</c>, …).</summary>
        public IReadOnlyList<string> Platforms { get; }

        /// <summary>Other extensions (by name) it requires.</summary>
        public IReadOnlyList<string> Dependencies { get; }
        public Schema InputSchema { get; }
        public Schema OutputSchema { get; }

        public bool Supports(string platform) => Platforms.Contains("any") || Platforms.Contains(platform, StringComparer.OrdinalIgnoreCase);

        public override string ToString() => $"{Point}:{Name}@{Version}";
    }

    /// <summary>A registered extension: its description and the object implementing it.</summary>
    public sealed class RegisteredExtension
    {
        internal RegisteredExtension(ExtensionDescriptor descriptor, object instance)
        {
            Descriptor = descriptor;
            Instance = instance;
        }

        public ExtensionDescriptor Descriptor { get; }
        public object Instance { get; }
    }

    /// <summary>
    /// Discovers third-party extensions without modifying Core (SPEC §20). Each context has its
    /// own registry, so contexts can use different extension sets.
    /// </summary>
    public sealed class ExtensionRegistry
    {
        private readonly object _sync = new object();
        private readonly List<RegisteredExtension> _items = new List<RegisteredExtension>();

        public void Register(ExtensionDescriptor descriptor, object instance)
        {
            if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            lock (_sync)
            {
                if (_items.Any(i => i.Descriptor.Point == descriptor.Point && i.Descriptor.Name == descriptor.Name))
                    throw new InvalidOperationException($"An extension '{descriptor.Name}' is already registered for {descriptor.Point}.");
                foreach (var dep in descriptor.Dependencies)
                    if (!_items.Any(i => i.Descriptor.Name == dep))
                        throw new InvalidOperationException($"Extension '{descriptor.Name}' depends on '{dep}', which is not registered.");
                _items.Add(new RegisteredExtension(descriptor, instance));
            }
        }

        public IReadOnlyList<RegisteredExtension> All
        {
            get { lock (_sync) return _items.ToList(); }
        }

        public IReadOnlyList<RegisteredExtension> For(string point)
        {
            lock (_sync) return _items.Where(i => i.Descriptor.Point == point).ToList();
        }

        public T Get<T>(string point, string name) where T : class
        {
            lock (_sync) return _items.FirstOrDefault(i => i.Descriptor.Point == point && i.Descriptor.Name == name)?.Instance as T;
        }

        public bool Unregister(string point, string name)
        {
            lock (_sync)
            {
                if (_items.Any(i => i.Descriptor.Dependencies.Contains(name)))
                    throw new InvalidOperationException($"Other extensions depend on '{name}'.");
                return _items.RemoveAll(i => i.Descriptor.Point == point && i.Descriptor.Name == name) > 0;
            }
        }
    }
}
