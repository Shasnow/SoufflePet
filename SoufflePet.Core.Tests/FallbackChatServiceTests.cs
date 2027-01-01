// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Xunit;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Tests;

/// <summary>辅助模型回退：只在产出任何内容前失败才换模型，已开始输出后不再回退。</summary>
public sealed class FallbackChatServiceTests
{
    private static SouffleSettings BuildSettings()
    {
        var settings = new SouffleSettings();
        settings.ChatProviders.Add(new ChatProviderConfig
        {
            Name = "p",
            BaseUrl = "https://example.test/v1",
            ApiKey = "k",
            Models =
            [
                new ChatProviderModel { ModelId = "primary", IsActive = true },
                new ChatProviderModel { ModelId = "aux1", IsActive = true },
                new ChatProviderModel { ModelId = "aux2", IsActive = true },
            ],
        });
        settings.RebuildChatModels();
        return settings;
    }

    private static ChatModelConfig Model(SouffleSettings settings, string id) =>
        settings.ChatModels.First(model => model.ModelId == id);

    [Fact]
    public async Task FallsBackWhenFirstModelFailsBeforeOutput()
    {
        var settings = BuildSettings();
        settings.AuxiliaryModelKeys = [ChatModelConfig.KeyOf("p", "aux1")];
        var attempts = new List<string>();
        var inner = new FakeInner((model, _) =>
        {
            attempts.Add(model.ModelId);
            return model.ModelId == "primary" ? Failing() : Yields("来自 aux1");
        });

        var service = new FallbackChatService(inner, settings);
        var events = await CollectAsync(service.StreamAsync(Model(settings, "primary"), [], CancellationToken.None));

        Assert.Equal(new[] { "primary", "aux1" }, attempts);
        var delta = Assert.IsType<LlmTextDelta>(Assert.Single(events));
        Assert.Equal("来自 aux1", delta.Text);
    }

    [Fact]
    public async Task DoesNotFallBackAfterPartialOutput()
    {
        var settings = BuildSettings();
        settings.AuxiliaryModelKeys = [ChatModelConfig.KeyOf("p", "aux1")];
        var attempts = new List<string>();
        var inner = new FakeInner((model, _) =>
        {
            attempts.Add(model.ModelId);
            return model.ModelId == "primary" ? PartialThenFail() : Yields("不应到达");
        });

        var service = new FallbackChatService(inner, settings);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(service.StreamAsync(Model(settings, "primary"), [], CancellationToken.None)));

        Assert.Equal(new[] { "primary" }, attempts);
    }

    [Fact]
    public async Task NoAuxiliaryKeepsSingleAttempt()
    {
        var settings = BuildSettings();
        var attempts = new List<string>();
        var inner = new FakeInner((model, _) =>
        {
            attempts.Add(model.ModelId);
            return Failing();
        });

        var service = new FallbackChatService(inner, settings);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(service.StreamAsync(Model(settings, "primary"), [], CancellationToken.None)));

        Assert.Equal(new[] { "primary" }, attempts);
    }

    [Fact]
    public async Task FallsBackWhenFirstModelTimesOut()
    {
        // 请求超时是 TaskCanceledException（OperationCanceledException 子类）且调用方未取消：仍应回退
        var settings = BuildSettings();
        settings.AuxiliaryModelKeys = [ChatModelConfig.KeyOf("p", "aux1")];
        var attempts = new List<string>();
        var inner = new FakeInner((model, _) =>
        {
            attempts.Add(model.ModelId);
            return model.ModelId == "primary" ? Timeout() : Yields("来自 aux1");
        });

        var service = new FallbackChatService(inner, settings);
        var events = await CollectAsync(service.StreamAsync(Model(settings, "primary"), [], CancellationToken.None));

        Assert.Equal(new[] { "primary", "aux1" }, attempts);
        var delta = Assert.IsType<LlmTextDelta>(Assert.Single(events));
        Assert.Equal("来自 aux1", delta.Text);
    }

    [Fact]
    public async Task DoesNotFallBackWhenCallerCancels()
    {
        var settings = BuildSettings();
        settings.AuxiliaryModelKeys = [ChatModelConfig.KeyOf("p", "aux1")];
        var attempts = new List<string>();
        using var cts = new CancellationTokenSource();
        var inner = new FakeInner((model, _) =>
        {
            attempts.Add(model.ModelId);
            if (model.ModelId != "primary") return Yields("不应到达");
            cts.Cancel();
            return Timeout();
        });

        var service = new FallbackChatService(inner, settings);
        await Assert.ThrowsAsync<TaskCanceledException>(async () =>
            await CollectAsync(service.StreamAsync(Model(settings, "primary"), [], cts.Token)));

        Assert.Equal(new[] { "primary" }, attempts);
    }

    [Fact]
    public async Task LastModelTimeoutBecomesTimeoutException()
    {
        // 没有下一个模型可回退时，调用方未取消的超时要报失败，不能当成用户点了停止
        var settings = BuildSettings();
        var inner = new FakeInner((_, _) => Timeout());
        var service = new FallbackChatService(inner, settings);

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await CollectAsync(service.StreamAsync(Model(settings, "primary"), [], CancellationToken.None)));
    }

    private static async Task<List<LlmStreamEvent>> CollectAsync(IAsyncEnumerable<LlmStreamEvent> source)
    {
        var events = new List<LlmStreamEvent>();
        await foreach (var evt in source) events.Add(evt);
        return events;
    }

    private static async IAsyncEnumerable<LlmStreamEvent> Yields(string text)
    {
        await Task.Yield();
        yield return new LlmTextDelta(text);
    }

    private static async IAsyncEnumerable<LlmStreamEvent> Failing()
    {
        await Task.Yield();
        // 条件抛错，避免编译器把后面的 yield 判定为不可达而告警
        if (DateTime.UtcNow.Year > 2000) throw new InvalidOperationException("boom");
        yield return new LlmTextDelta("unreachable");
    }

    private static async IAsyncEnumerable<LlmStreamEvent> PartialThenFail()
    {
        yield return new LlmTextDelta("半");
        await Task.Yield();
        throw new InvalidOperationException("boom");
    }

    private static async IAsyncEnumerable<LlmStreamEvent> Timeout()
    {
        await Task.Yield();
        if (DateTime.UtcNow.Year > 2000) throw new TaskCanceledException("timeout");
        yield return new LlmTextDelta("unreachable");
    }

    private sealed class FakeInner(
        Func<ChatModelConfig, CancellationToken, IAsyncEnumerable<LlmStreamEvent>> stream) : ILlmChatService
    {
        public IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            ChatModelConfig model,
            IReadOnlyList<ChatMessage> history,
            CancellationToken cancellationToken,
            IChatSession? session = null) => stream(model, cancellationToken);

        public async IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
            ChatModelConfig model,
            IReadOnlyList<ChatMessage> history,
            string instruction,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            yield break;
        }
    }
}
