using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using AroAro.DataCore;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Serialization;
using Xunit;

namespace DataCore.Tests.Compute;

/// <summary>Review of #186 (finding 4): every malformed worker reply becomes an <see cref="OperatorException"/>.</summary>
public class WorkerReplyTests
{
    private sealed class Fixed : IWorkerChannel
    {
        private readonly byte[] _reply;
        public Fixed(byte[] reply) { _reply = reply; }
        public Task<byte[]> SendAsync(byte[] request, CancellationToken ct) => Task.FromResult(_reply);
    }

    private static byte[] Frame(string headerJson, params byte[][] payloads)
    {
        var h = Encoding.UTF8.GetBytes(headerJson);
        var ms = new MemoryStream();
        ms.Write(new byte[] { 68, 67, 87, 49, (byte)h.Length, (byte)(h.Length >> 8), (byte)(h.Length >> 16), (byte)(h.Length >> 24) });
        ms.Write(h);
        foreach (var p in payloads) ms.Write(p);
        return ms.ToArray();
    }

    public static IEnumerable<object[]> Malformed()
    {
        var good = WorkerFrame.Arrow(new RowSet(AroAro.DataCore.Model.Schema.Builder().Add("x", AroAro.DataCore.Model.DataType.Int64).Build(), new List<object[]> { new object[] { 1L } }));
        var truncated = new byte[good.Length - 20];
        System.Array.Copy(good, truncated, truncated.Length);
        var schemaLess = new MemoryStream();
        using (var w = new ArrowStreamWriter(schemaLess, new Apache.Arrow.Schema(new[] { new Field("x", Apache.Arrow.Types.Int64Type.Default, true) }, null), leaveOpen: true)) w.WriteEnd();
        yield return new object[] { "truncated arrow payload", Frame($"{{\"outputs\":[{{\"port\":\"result\",\"kind\":\"table\",\"bytes\":{truncated.Length}}}]}}", truncated) };
        yield return new object[] { "outputs as an object", Frame("{\"outputs\":{\"port\":\"r\"}}") };
        yield return new object[] { "header length 0x7FFFFFFF", new byte[] { 68, 67, 87, 49, 0xff, 0xff, 0xff, 0x7f, 0 } };
        yield return new object[] { "header length 0xFFFFFFFF", new byte[] { 68, 67, 87, 49, 0xff, 0xff, 0xff, 0xff, 0 } };
        yield return new object[] { "payload size near int.MaxValue", Frame("{\"outputs\":[{\"port\":\"r\",\"kind\":\"table\",\"bytes\":2147483640}]}", new byte[] { 1, 2, 3 }) };
        yield return new object[] { "payload size 1e20", Frame("{\"outputs\":[{\"port\":\"r\",\"kind\":\"table\",\"bytes\":1e20}]}") };
        yield return new object[] { "negative payload size", Frame("{\"outputs\":[{\"port\":\"r\",\"kind\":\"table\",\"bytes\":-4}]}") };
        yield return new object[] { "header is an array", Frame("[1]") };
        yield return new object[] { "header is not JSON", Frame("{") };
        yield return new object[] { "port is a number", Frame("{\"outputs\":[{\"port\":7,\"kind\":\"scalar\",\"value\":1}]}") };
        yield return new object[] { "unknown kind", Frame("{\"outputs\":[{\"port\":\"r\",\"kind\":\"tensor\"}]}") };
        yield return new object[] { "error is a string", Frame("{\"error\":\"boom\"}") };
        yield return new object[] { "arrow without schema or batch", Frame($"{{\"outputs\":[{{\"port\":\"r\",\"kind\":\"table\",\"bytes\":{schemaLess.Length}}}]}}", schemaLess.ToArray()) };
        yield return new object[] { "garbage arrow", Frame("{\"outputs\":[{\"port\":\"r\",\"kind\":\"table\",\"bytes\":12}]}", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }) };
        yield return new object[] { "no reply", null };
    }

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task Malformed_Replies_Are_Operator_Errors(string what, byte[] reply)
    {
        var exec = new ArrowWorkerExecutor("w", new Fixed(reply));
        var ex = await Record.ExceptionAsync(() => exec.ExecuteAsync("op", new Dictionary<string, OperatorValue>(), null, CancellationToken.None));
        Assert.True(ex is OperatorException, $"{what}: {ex?.GetType().Name ?? "no exception"}: {ex?.Message}");
    }

    [Fact]
    public void Parse_Rejects_Lengths_That_Would_Overflow()
    {
        Assert.Throws<FormatException>(() => WorkerFrame.Parse(new byte[] { 68, 67, 87, 49, 0xff, 0xff, 0xff, 0x7f, 0 }));
        Assert.Throws<FormatException>(() => WorkerFrame.Parse(Frame("{\"outputs\":[{\"port\":\"r\",\"kind\":\"table\",\"bytes\":2147483647}]}", new byte[] { 1 })));
    }
}
