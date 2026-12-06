using System;
using AroAro.DataCore.Plan;
using Unity.Collections;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Bulk output of query results for rendering many entities without one GameObject per row
    /// (SPEC §14.3 批量输出): NativeArray for Jobs/Burst/ECS, ComputeBuffer for shaders, and
    /// instance matrices for GPU instancing. Missing values become NaN (or the given default).
    /// </summary>
    public static class DataBatchExport
    {
        /// <summary>One float per row from a numeric field.</summary>
        public static NativeArray<float> ToNativeArray(QueryResult result, string field, Allocator allocator, float missing = float.NaN)
            => ToNativeArray(result, new[] { field }, allocator, missing);

        /// <summary>Fields interleaved per row: [r0.f0, r0.f1, …, r1.f0, …].</summary>
        public static NativeArray<float> ToNativeArray(QueryResult result, string[] fields, Allocator allocator, float missing = float.NaN)
        {
            var idx = Indexes(result, fields);
            var a = new NativeArray<float>(result.Count * idx.Length, allocator, NativeArrayOptions.UninitializedMemory);
            int k = 0;
            foreach (var row in result.Rows)
                foreach (var i in idx) a[k++] = row[i] == null ? missing : (float)TypeRules.ToDouble(row[i]);
            return a;
        }

        /// <summary>Fills a compute buffer (stride = 4 bytes × fields) with the fields interleaved per row.</summary>
        public static void Fill(ComputeBuffer buffer, QueryResult result, params string[] fields)
        {
            if (buffer.stride != fields.Length * sizeof(float)) throw new ArgumentException($"Buffer stride {buffer.stride} does not match {fields.Length} float fields.");
            if (buffer.count < result.Count) throw new ArgumentException($"Buffer holds {buffer.count} elements; the result has {result.Count} rows.");
            using var data = ToNativeArray(result, fields, Allocator.Temp);
            buffer.SetData(data);
        }

        /// <summary>A new compute buffer holding the fields; the caller releases it.</summary>
        public static ComputeBuffer ToComputeBuffer(QueryResult result, params string[] fields)
        {
            var b = new ComputeBuffer(Math.Max(1, result.Count), fields.Length * sizeof(float));
            Fill(b, result, fields);
            return b;
        }

        /// <summary>Instance transforms from position fields and an optional uniform scale field (GPU instancing).</summary>
        public static NativeArray<Matrix4x4> ToMatrices(QueryResult result, string x, string y, string z, string scale = null, Allocator allocator = Allocator.Persistent, float defaultScale = 1f)
        {
            int ix = Index(result, x), iy = Index(result, y), iz = Index(result, z), isc = scale == null ? -1 : Index(result, scale);
            var m = new NativeArray<Matrix4x4>(result.Count, allocator, NativeArrayOptions.UninitializedMemory);
            int k = 0;
            foreach (var row in result.Rows)
            {
                var p = new Vector3(F(row[ix]), F(row[iy]), F(row[iz]));
                float s = isc < 0 || row[isc] == null ? defaultScale : (float)TypeRules.ToDouble(row[isc]);
                m[k++] = Matrix4x4.TRS(p, Quaternion.identity, new Vector3(s, s, s));
            }
            return m;
        }

        /// <summary>Draws a mesh once per matrix with GPU instancing, in batches of 1023.</summary>
        public static void DrawInstanced(Mesh mesh, Material material, NativeArray<Matrix4x4> matrices, int submesh = 0)
        {
            const int batch = 1023;
            var buffer = new Matrix4x4[batch];
            for (int start = 0; start < matrices.Length; start += batch)
            {
                int n = Math.Min(batch, matrices.Length - start);
                NativeArray<Matrix4x4>.Copy(matrices, start, buffer, 0, n);
                Graphics.DrawMeshInstanced(mesh, submesh, material, buffer, n);
            }
        }

        private static float F(object v) => v == null ? 0f : (float)TypeRules.ToDouble(v);

        private static int Index(QueryResult r, string field)
        {
            int i = r.Schema.IndexOf(field);
            if (i < 0) throw new ArgumentException($"No field '{field}'.");
            if (!r.Schema.Fields[i].Type.IsNumeric) throw new ArgumentException($"Field '{field}' is not numeric.");
            return i;
        }

        private static int[] Indexes(QueryResult r, string[] fields)
        {
            var idx = new int[fields.Length];
            for (int i = 0; i < fields.Length; i++) idx[i] = Index(r, fields[i]);
            return idx;
        }
    }
}
