// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;

namespace SoufflePet.Core.Tests;

/// <summary>辅助模型设置的校验、归一化与提供商改名同步。</summary>
public sealed class AuxiliaryModelSettingsTests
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
                new ChatProviderModel { ModelId = "aux3", IsActive = true },
                new ChatProviderModel { ModelId = "aux4", IsActive = true },
                new ChatProviderModel { ModelId = "off", IsActive = false },
            ],
        });
        settings.RebuildChatModels();
        return settings;
    }

    private static string Key(string provider, string modelId) => ChatModelConfig.KeyOf(provider, modelId);

    [Fact]
    public void TrySetAuxiliaryModelsRejectsUnknownOrDisabledModel()
    {
        var settings = BuildSettings();

        Assert.NotNull(settings.TrySetAuxiliaryModels([Key("p", "off")]));
        Assert.Empty(settings.AuxiliaryModelKeys);

        Assert.NotNull(settings.TrySetAuxiliaryModels([Key("p", "nope")]));
        Assert.Empty(settings.AuxiliaryModelKeys);
    }

    [Fact]
    public void TrySetAuxiliaryModelsDeduplicatesAndKeepsOrder()
    {
        var settings = BuildSettings();

        var error = settings.TrySetAuxiliaryModels(
            [Key("p", "aux2"), Key("p", "aux1"), Key("p", "aux2"), "  "]);

        Assert.Null(error);
        Assert.Equal(new[] { Key("p", "aux2"), Key("p", "aux1") }, settings.AuxiliaryModelKeys);
    }

    [Fact]
    public void TrySetAuxiliaryModelsRejectsMoreThanThree()
    {
        var settings = BuildSettings();

        var error = settings.TrySetAuxiliaryModels(
            [Key("p", "aux1"), Key("p", "aux2"), Key("p", "aux3"), Key("p", "aux4")]);

        Assert.NotNull(error);
        // 校验失败不改动已有配置
        Assert.Empty(settings.AuxiliaryModelKeys);
    }

    [Fact]
    public void RebuildChatModelsPrunesAuxiliaryKeysOfDisabledModels()
    {
        var settings = BuildSettings();
        Assert.Null(settings.TrySetAuxiliaryModels([Key("p", "aux1"), Key("p", "aux2")]));

        settings.ChatProviders[0].Models.First(model => model.ModelId == "aux1").IsActive = false;
        settings.RebuildChatModels();

        Assert.Equal(new[] { Key("p", "aux2") }, settings.AuxiliaryModelKeys);
    }

    [Fact]
    public void RenameProviderUpdatesSelectedAndAuxiliaryKeys()
    {
        var settings = BuildSettings();
        settings.ChatModelKey = Key("p", "primary");
        Assert.Null(settings.TrySetAuxiliaryModels([Key("p", "aux1")]));

        settings.ChatProviders[0].Name = "renamed";
        settings.RenameProvider("p", "renamed");
        settings.RebuildChatModels();

        Assert.Equal(Key("renamed", "primary"), settings.ChatModelKey);
        Assert.Equal(new[] { Key("renamed", "aux1") }, settings.AuxiliaryModelKeys);
    }

    [Fact]
    public void NullAuxiliaryKeysInJsonNormalizeToEmptyWithoutReset()
    {
        const string json = """
        {
          "PetName": "测试称呼",
          "AuxiliaryModelKeys": null,
          "TitleGenerationEnabled": false,
          "ChatProviders": [
            { "Name": "p", "BaseUrl": "https://example.test/v1", "ApiKey": "k",
              "Models": [ { "ModelId": "m", "IsActive": true } ] }
          ]
        }
        """;
        var settings = JsonSerializer.Deserialize<SouffleSettings>(json)!;
        settings.Normalize();

        Assert.Equal("测试称呼", settings.PetName);
        Assert.Empty(settings.AuxiliaryModelKeys);
        Assert.False(settings.TitleGenerationEnabled);
        Assert.Single(settings.ChatProviders);
    }
}
