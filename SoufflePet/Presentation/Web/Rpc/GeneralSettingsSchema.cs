// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using SoufflePet.Core.Models;

namespace SoufflePet.Presentation.Web.Rpc;

/// <summary>
/// 通用设置页的字段登记：反射读取 <see cref="SouffleSettings" /> 上带 <see cref="DisplayAttribute" />
/// 且 GroupName 非空的属性，用 DataAnnotations 描述标签 / 说明 / 分组 / 排序，用 <see cref="RangeAttribute" />
/// 约束数字范围、<see cref="DataTypeAttribute" /> 标记密码框、枚举成员的 <see cref="DisplayAttribute" />
/// 提供下拉文案，从而不必在代码里重复维护字段清单。
/// 保存时只给属性赋值，落盘与运行时副作用由 App 组合根的 PropertyChanged 订阅统一处理。
/// </summary>
internal static class GeneralSettingsSchema
{
    internal sealed record Field(
        string Key,
        string Label,
        string? Description,
        string Kind,
        IReadOnlyList<string>? Options,
        IReadOnlyDictionary<string, string>? OptionLabels,
        Func<SouffleSettings, object?> Get,
        Action<SouffleSettings, JsonElement> Set);

    private sealed record Entry(string Key, string Group, int Order, Field Field);

    private static readonly IReadOnlyList<Entry> Entries = BuildEntries();

    internal static readonly IReadOnlyList<Field> Fields = Entries.Select(entry => entry.Field).ToList();

    /// <summary>字段分组：按各组最小 Order 排序，组内按 Order 排序。</summary>
    internal static readonly IReadOnlyList<(string Title, string[] Keys)> Groups = Entries
        .GroupBy(entry => entry.Group)
        .OrderBy(group => group.Min(entry => entry.Order))
        .Select(group => (group.Key, group.OrderBy(entry => entry.Order).Select(entry => entry.Key).ToArray()))
        .ToList();

    internal static Field? Find(string key) =>
        Fields.FirstOrDefault(field => string.Equals(field.Key, key, StringComparison.Ordinal));

    private static IReadOnlyList<Entry> BuildEntries()
    {
        var entries = new List<Entry>();
        foreach (var property in typeof(SouffleSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var display = property.GetCustomAttribute<DisplayAttribute>();
            if (display is null || string.IsNullOrWhiteSpace(display.GroupName)) continue;
            if (!property.CanRead || !property.CanWrite) continue;
            if (!TryDescribeKind(property.PropertyType, property.GetCustomAttribute<DataTypeAttribute>(),
                    out var kind, out var options, out var optionLabels))
                continue;

            var prop = property; // 闭包捕获，避免循环变量共享
            var range = prop.GetCustomAttribute<RangeAttribute>();
            var description = string.IsNullOrWhiteSpace(display.Description)
                ? prop.GetCustomAttribute<DescriptionAttribute>()?.Description
                : display.Description;

            var field = new Field(
                prop.Name,
                string.IsNullOrWhiteSpace(display.Name) ? prop.Name : display.Name!,
                description,
                kind,
                options,
                optionLabels,
                settings => prop.GetValue(settings),
                (settings, value) => SetValue(prop, range, settings, value));

            entries.Add(new Entry(prop.Name, display.GroupName!, display.GetOrder() ?? 10000, field));
        }

        return entries;
    }

    private static bool TryDescribeKind(
        Type type,
        DataTypeAttribute? dataType,
        out string kind,
        out IReadOnlyList<string>? options,
        out IReadOnlyDictionary<string, string>? optionLabels)
    {
        options = null;
        optionLabels = null;

        if (type == typeof(bool))
        {
            kind = "boolean";
            return true;
        }

        if (type == typeof(int))
        {
            kind = "number";
            return true;
        }

        if (type == typeof(string))
        {
            kind = dataType?.DataType == DataType.Password ? "password" : "text";
            return true;
        }

        if (type.IsEnum)
        {
            var names = Enum.GetNames(type);
            var labels = new Dictionary<string, string>();
            foreach (var name in names)
            {
                var member = type.GetField(name);
                var label = member?.GetCustomAttribute<DisplayAttribute>()?.Name;
                labels[name] = string.IsNullOrWhiteSpace(label) ? name : label;
            }

            kind = "select";
            options = names;
            optionLabels = labels;
            return true;
        }

        kind = "text";
        return false;
    }

    private static void SetValue(PropertyInfo property, RangeAttribute? range, SouffleSettings settings, JsonElement value)
    {
        var type = property.PropertyType;
        object? converted;

        if (type == typeof(bool))
        {
            converted = value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw Invalid(property.Name, "布尔值"),
            };
        }
        else if (type == typeof(int))
        {
            var number = ReadInt(property.Name, value);
            if (range?.Minimum is int min && range.Maximum is int max) number = Math.Clamp(number, min, max);
            converted = number;
        }
        else if (type == typeof(string))
        {
            converted = value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : throw Invalid(property.Name, "文本");
        }
        else if (type.IsEnum)
        {
            var text = value.ValueKind == JsonValueKind.String ? (value.GetString() ?? string.Empty).Trim() : string.Empty;
            if (!Enum.TryParse(type, text, ignoreCase: true, out var parsed) || !Enum.IsDefined(type, parsed!))
                throw new BridgeRpcException("invalid_argument", $"「{property.Name}」取值不合法");
            converted = parsed;
        }
        else
        {
            throw Invalid(property.Name, type.Name);
        }

        property.SetValue(settings, converted);
    }

    private static int ReadInt(string key, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) return parsed;
        throw Invalid(key, "整数");
    }

    private static BridgeRpcException Invalid(string key, string expected) =>
        new("invalid_argument", $"「{key}」需要{expected}");
}
