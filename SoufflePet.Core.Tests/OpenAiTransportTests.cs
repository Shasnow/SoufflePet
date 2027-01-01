// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using SoufflePet.Core.Services.Llm;
using Xunit;

namespace SoufflePet.Core.Tests;

public class OpenAiTransportTests
{
    [Fact]
    public async Task OpenAiSdkParsesStreamingToolCallWithEmptyTypeAfterFix()
    {
        // 上游中转站常见畸形分片：后续参数分片的 tool_calls[].type 是空字符串
        const string sse =
            "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"\",\"function\":{\"name\":\"ping\",\"arguments\":\"\"}}]},\"finish_reason\":null}]}\n\n" +
            "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"type\":\"\",\"function\":{\"arguments\":\"{\\\"x\\\":1}\"}}]},\"finish_reason\":null}]}\n\n" +
            "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" +
            "data: [DONE]\n";

        var handler = new EmptyToolCallTypeFixHandler
        {
            InnerHandler = new StubHandler(sse),
        };
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("http://localhost:1/v1"),
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
        };
        using var client = new ChatClient("m", new ApiKeyCredential("k"), options).AsIChatClient();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync("hi"))
            updates.Add(update);

        var calls = updates.ToChatResponse().Messages
            .SelectMany(message => message.Contents)
            .OfType<FunctionCallContent>()
            .ToList();
        var call = Assert.Single(calls);
        Assert.Equal("ping", call.Name);
        Assert.NotNull(call.Arguments);
        Assert.Equal("1", call.Arguments!["x"]?.ToString());
    }
    [Fact]
    public async Task RewritesEmptyToolCallTypeInStreamedSseChunks()
    {
        const string input =
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"arguments\":\"\"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"type\":\"\",\"function\":{\"arguments\":\"{\\\"路径\\\":\\\"中文\\\"}\"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"},\"finish_reason\":\"tool_calls\"}]}\n\n" +
            "data: [DONE]\n";

        var output = await ReadAllAsync(new ToolCallTypeRewriteStream(new ChunkedReadStream(Encoding.UTF8.GetBytes(input), 3)));

        var expected = input.Replace("\"type\":\"\"", "\"type\":\"function\"");
        Assert.Equal(expected, output);
    }

    [Fact]
    public async Task RewritesSpacedEmptyTypeAndTrailingLineWithoutNewline()
    {
        const string input =
            "data: {\"type\": \"\", \"text\": \"ok\"}";
        var output = await ReadAllAsync(new ToolCallTypeRewriteStream(new ChunkedReadStream(Encoding.UTF8.GetBytes(input), 2)));
        Assert.Equal("data: {\"type\":\"function\", \"text\": \"ok\"}", output);
    }

    [Fact]
    public async Task LeavesNormalLinesUntouched()
    {
        const string input = "data: {\"choices\":[{\"delta\":{\"content\":\"普通文本\"}}]}\n\ndata: [DONE]\n";
        var output = await ReadAllAsync(new ToolCallTypeRewriteStream(new ChunkedReadStream(Encoding.UTF8.GetBytes(input), 5)));
        Assert.Equal(input, output);
    }

    private static async Task<string> ReadAllAsync(Stream stream)
    {
        using var output = new MemoryStream();
        var buffer = new byte[7];
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            output.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(output.ToArray());
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
            });
    }

    private sealed class ChunkedReadStream(byte[] data, int chunkSize) : Stream
    {
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Math.Min(Math.Min(chunkSize, buffer.Length), data.Length - _offset);
            if (count <= 0) return ValueTask.FromResult(0);
            data.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(chunkSize, count), data.Length - _offset);
            if (n <= 0) return 0;
            Array.Copy(data, _offset, buffer, offset, n);
            _offset += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
