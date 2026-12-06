using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// Contributes a custom logical type (SPEC §5.2 "Extended", extension point
    /// <c>IDataTypeProvider</c> in §20). The provider owns the type's value representation:
    /// validation, equality (via the normalized CLR value) and serialization.
    /// </summary>
    public interface IDataTypeProvider
    {
        /// <summary>Extension type name (<see cref="DataType.ExtensionName"/>), or <c>"geometry"</c> to provide geometry.</summary>
        string Name { get; }

        /// <summary>Semantic version of the provider.</summary>
        string Version { get; }

        /// <summary>Converts an input value to the type's representation without loss.</summary>
        bool TryNormalize(object value, out object result, out string error);

        JsonNode ToJson(object value);

        object FromJson(JsonNode node);
    }

    /// <summary>Resolves extension and geometry types to their providers.</summary>
    public sealed class TypeResolver
    {
        private readonly ConcurrentDictionary<string, IDataTypeProvider> _providers =
            new ConcurrentDictionary<string, IDataTypeProvider>(StringComparer.Ordinal);

        public void Register(IDataTypeProvider provider)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            if (!_providers.TryAdd(provider.Name, provider))
                throw new InvalidOperationException($"A type provider named '{provider.Name}' is already registered.");
        }

        public IEnumerable<IDataTypeProvider> Providers => _providers.Values;

        public IDataTypeProvider Resolve(DataType type)
        {
            if (type == null) return null;
            string key = type.Kind == DataTypeKind.Geometry ? "geometry" : type.ExtensionName;
            return key != null && _providers.TryGetValue(key, out var p) ? p : type.Kind == DataTypeKind.Geometry ? BuiltInGeometry : null;
        }

        /// <summary>Geometry is built in (SPEC §5.2); a registered "geometry" provider replaces it.</summary>
        internal static readonly IDataTypeProvider BuiltInGeometry = new AroAro.DataCore.Models.GeometryTypeProvider();

        internal static IDataTypeProvider ResolveOrBuiltIn(TypeResolver resolver, DataType type)
            => resolver?.Resolve(type) ?? (type?.Kind == DataTypeKind.Geometry ? BuiltInGeometry : null);
    }

    /// <summary>Time zone lookup that tolerates platforms with partial zone data.</summary>
    internal static class TimeZones
    {
        public static bool TryFind(string id, out TimeZoneInfo zone)
        {
            zone = null;
            if (string.IsNullOrEmpty(id)) return false;
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                return true;
            }
            catch (Exception)
            {
                // IL2CPP and some Mono builds lack zone data, or only know Windows ids.
                return false;
            }
        }
    }
}
