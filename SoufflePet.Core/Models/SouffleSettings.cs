// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;

namespace SoufflePet.Core.Models;

/// <summary>
/// 应用设置（用户数据目录下的 SoufflePet.json）：唯一事实源。属性变化触发 PropertyChanged，
/// 持久化与运行时副作用由订阅者统一处理（接线见 App 组合根），写入方（托盘菜单/
/// 设置界面等）只需给属性赋值，不自行 Save、不直接操作服务或窗口。
/// </summary>
/// <remarks>
/// 继承 <see cref="ObservableValidator" /> 以便给 <c>[ObservableProperty]</c> 附加 DataAnnotations
/// （通用设置页据此反射生成表单）。校验目前不参与流程：不调用 ValidateAllProperties/HasErrors，
/// 越界值仍由 <see cref="Normalize" /> 与 <see cref="GeneralSettingsSchema" /> 的 Range 夹取处理。
/// </remarks>
public partial class SouffleSettings : ObservableValidator
{
    /// <summary>设置文件完整路径：用户数据目录（默认 ~/.souffle）下的 SoufflePet.json，可用 SOUFFLEPET_DATA_DIR 重定向。</summary>
    public static string SettingsFilePath => SoufflePaths.SettingsFile;

    private static readonly JsonSerializerOptions JsonSerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // 继承 ObservableValidator 后基类暴露了只读的 HasErrors，默认会被序列化进配置文件；
        // 这里只写可写属性（即真正的配置项），避免把校验状态写进 SoufflePet.json。
        IgnoreReadOnlyProperties = true
    };

    /// <summary>
    /// 保存串行化：App 的 PropertyChanged 与设置 API 可能从不同线程同时落盘，
    /// 且设置文件是进程级唯一资源（不同实例也会写同一路径），因此锁必须是静态的。
    /// </summary>
    private static readonly Lock SaveGate = new();

    [ObservableProperty]
    [Description("是否启用自动表情（检测到游戏/音乐应用自动切换表情，进程白名单见 autoexpression.json）")]
    public partial bool AutoExpressionEnabled { get; set; } = true;

    /// <summary>自动表情轮询间隔（秒）</summary>
    public float AutoExpressionPollSeconds { get; init; } = 3f;

    /// <summary>当前模型在游戏状态下使用的表情名：跟随 Live2DModels 里当前模型的配置，无模型时为空。</summary>
    [JsonIgnore]
    public string AutoExpressionGameExpression => ActiveLive2DModel?.GameExpression ?? string.Empty;

    /// <summary>当前模型在音乐状态下使用的表情名：跟随 Live2DModels 里当前模型的配置，无模型时为空。</summary>
    [JsonIgnore]
    public string AutoExpressionMusicExpression => ActiveLive2DModel?.MusicExpression ?? string.Empty;

    [Description("自动表情应用列表")]
    public List<AppEntry> AutoExpressionApps { get; init; } = AppEntry.BuildDefaults();

    [ObservableProperty]
    [Description("是否启用口型律动（自动表情处于 music 状态时，系统播放声音驱动嘴部开合）")]
    public partial bool LipSyncEnabled { get; set; } = true;

    [ObservableProperty]
    [Description("是否启用目光跟随（视线跟随鼠标移动）")]
    public partial bool GazeFollowEnabled { get; set; } = true;

    [ObservableProperty]
    [Description("是否启用游戏输入联动")]
    public partial bool GamepadEnabled { get; set; } = true;

    [ObservableProperty]
    [Description("是否启用常显手柄（不等待游戏检测，直接显示手柄并驱动）")]
    public partial bool GamepadManual { get; set; }

    [ObservableProperty]
    [Description("是否启用常显音乐模式（不等待音乐检测，直接显示音乐表情并驱动口型律动）")]
    public partial bool MusicManual { get; set; }

    [ObservableProperty]
    [Description("是否显示帧率")]
    public partial bool IsShowFps { get; set; }

    [ObservableProperty]
    [Description("渲染帧率上限：0 = 跟随显示器刷新率（默认）；90/60/30 省 CPU/GPU，取刷新率约整数分之一的档位出帧最稳（180 Hz 屏：90/60/30）")]
    public partial int MaxFps { get; set; }

    [ObservableProperty]
    [Description("是否开机自启动（写入当前用户 HKCU/.../Run 注册表项）")]
    public partial bool StartWithWindows { get; set; }

    [Description("模型根目录（用户数据目录下的相对路径，默认 models）")]
    public string ModelsDirectory { get; init; } = "models";

    [Description("Live2D 模型列表：启动时加载上次选中的模型（默认第一个），运行中可从桌宠右键菜单切换")]
    public ObservableCollection<Live2DModelConfig> Live2DModels { get; set; } = [];

    /// <summary>当前加载的模型下标：切换模型时更新并随设置落盘，重启后沿用上次选中的模型。</summary>
    [ObservableProperty]
    [Description("当前加载的 Live2D 模型下标：右键菜单切换时写回，重启后沿用")]
    public partial int ActiveLive2DModelIndex { get; set; }

    /// <summary>当前选中的模型：列表为空时返回 null，下标越界时按第一个处理。</summary>
    [JsonIgnore]
    public Live2DModelConfig? ActiveLive2DModel =>
        Live2DModels.Count == 0
            ? null
            : Live2DModels[Math.Clamp(ActiveLive2DModelIndex, 0, Live2DModels.Count - 1)];

    /// <summary>
    /// 值没变也触发一次「当前模型下标」的变更通知：若只靠改写属性值，
    /// 移除当前模型后夹紧到的下标可能仍是原值，重载订阅就收不到通知（桌宠不会换模型）。
    /// 通知只发一次，因此不会像「先抖到 -1 再写回」那样产生两次落盘与两次重载。
    /// </summary>
    public void NotifyActiveLive2DModelIndexChanged() =>
        OnPropertyChanged(nameof(ActiveLive2DModelIndex));

    /// <summary>默认称呼：首次启动写入设置文件，之后可直接改 SoufflePet.json 调整。</summary>
    public const string DefaultPetName = "舒芙蕾";

    [ObservableProperty]
    [Description("桌面宠物的称呼（聊天窗口标题、输入提示、记忆自称与默认人设；修改后即时生效）")]
    public partial string PetName { get; set; } = DefaultPetName;

    [Description("大语言模型提供商列表（对话模型管理面板按提供商配置接口与密钥，并勾选可用模型）")]
    public ObservableCollection<ChatProviderConfig> ChatProviders { get; set; } = [];

    /// <summary>
    /// 对话窗口的模型选择列表：由 <see cref="ChatProviders" /> 里已启用的模型展开而来，
    /// 不单独落盘（唯一事实源是提供商配置），提供商配置变化后由 <see cref="RebuildChatModels" /> 重建。
    /// </summary>
    [JsonIgnore]
    [Description("对话窗口的模型选择列表（由 ChatProviders 里已启用的模型生成，不写回配置文件）")]
    public ObservableCollection<ChatModelConfig> ChatModels { get; } = [];

    [ObservableProperty]
    [Description("当前选择的对话模型：提供商/模型标识，为空表示未选择")]
    public partial string ChatModelKey { get; set; } = string.Empty;

    /// <summary>辅助模型最多可配置的个数。</summary>
    public const int MaxAuxiliaryModels = 3;

    /// <summary>
    /// 辅助模型键列表（引用 <see cref="ChatModels" /> 里已启用的模型）：用于生成会话标题等辅助用途，
    /// 不参与主对话模型的选择与回退；前一个辅助模型不可用时按顺序尝试下一个，顺序即优先级。
    /// 最多 <see cref="MaxAuxiliaryModels" /> 个。
    /// </summary>
    [ObservableProperty]
    [Description("辅助模型键列表（最多 3 个，用于生成会话标题等辅助用途；前一个不可用时按顺序回退下一个）")]
    public partial List<string> AuxiliaryModelKeys { get; set; } = [];

    /// <summary>是否用辅助模型自动生成会话标题（需要先配置至少一个辅助模型）。</summary>
    [ObservableProperty]
    [Description("是否用辅助模型自动生成会话标题（需要先配置至少一个辅助模型）")]
    public partial bool TitleGenerationEnabled { get; set; } = true;

    [ObservableProperty]
    [Description("对话模型的推理强度：low=低、high=高、max=最高；仅对勾选支持推理的模型随请求发送")]
    public partial string ChatReasoningEffort { get; set; } = ReasoningEffortLevels.Default;

    /// <summary>校验并写入推理强度：只接受 low/high/max，非法值返回 false 且不改动设置。</summary>
    public bool TrySetChatReasoningEffort(string? value)
    {
        if (!ReasoningEffortLevels.IsValid(value)) return false;
        ChatReasoningEffort = ReasoningEffortLevels.Normalize(value);
        return true;
    }

    /// <summary>
    /// 解析一个可用的对话模型键：优先使用传入的键，其次全局默认，最后回落到第一个可用模型；
    /// 没有任何可用模型时返回 null。禁用提供商或删除模型后统一用它避免悬空引用。
    /// </summary>
    public string? ResolveChatModelKey(string? preferred = null)
    {
        var key = string.IsNullOrWhiteSpace(preferred) ? ChatModelKey : preferred.Trim();
        if (ChatModels.Any(model => model.Key == key)) return key;
        if (ChatModels.Any(model => model.Key == ChatModelKey)) return ChatModelKey;
        return ChatModels.FirstOrDefault()?.Key;
    }

    /// <summary>默认人设：首次启动写入设置文件，之后可直接改 SoufflePet.json 调整。</summary>
    public static readonly string DefaultChatSystemPrompt = BuildDefaultChatSystemPrompt(DefaultPetName);

    /// <summary>默认人设的生成规则：人设面板的「填入默认人设」与首次启动共用同一份模板。</summary>
    public static string BuildDefaultChatSystemPrompt(string petName) =>
        $"你是「{petName}」，一个性格活泼、温柔、有点黏人的女孩，住在用户的电脑桌面上。" +
        "请用简短、口语化的中文回复，一般不超过三句话。不要使用颜文字或emoji。";

    [ObservableProperty]
    [Description("对话系统提示词（人设），为空表示不注入系统消息")]
    public partial string ChatSystemPrompt { get; set; } = DefaultChatSystemPrompt;

    [ObservableProperty]
    [Description("是否启用长期记忆（对话落盘与档案注入）")]
    public partial bool ChatMemoryEnabled { get; set; } = true;

    [ObservableProperty]
    [Display(Name = "时间感知", GroupName = "对话与 AI", Order = 10)]
    [Description("是否启用时间感知（每轮把当前本地时间附加到用户消息末尾；关闭后模型看不到任何时间信息）")]
    public partial bool TimeAwarenessEnabled { get; set; } = true;

    [ObservableProperty]
    [Display(Name = "最大工具调用轮数", GroupName = "对话与 AI", Order = 30)]
    [Range(1, 1000)]
    [Description("最大工具调用轮数：单轮对话里模型最多连续调用工具的轮数，超过后拒绝继续调用（1–1000）")]
    public partial int MaxToolRounds { get; set; } = 100;

    [Display(Name = "默认上下文窗口 (token)", GroupName = "对话与 AI", Order = 40)]
    [Range(MinContextWindowTokens, MaxContextWindowTokens)]
    [Description("默认上下文窗口长度（token）：模型未单独设置时使用；达到压缩触发阈值时自动压缩历史")]
    public int DefaultContextWindowTokens { get; set; } = 128 * 1024;

    /// <summary>允许的最小上下文窗口：再小会让压缩几乎每轮都触发。</summary>
    public const int MinContextWindowTokens = 64 * 1024;

    /// <summary>允许的最大上下文窗口：防止误填超大值导致请求远超模型能力。</summary>
    public const int MaxContextWindowTokens = 2_000_000;

    [Display(Name = "上下文压缩触发阈值 (%)", GroupName = "对话与 AI", Order = 45)]
    [Range(MinCompactionTriggerPercent, MaxCompactionTriggerPercent)]
    [Description("上下文占用达到模型窗口的这个百分比时自动压缩历史（默认 80）；越小越早压缩、更省窗口，越大保留更多原文")]
    public int ContextCompactionTriggerPercent { get; set; } = DefaultCompactionTriggerPercent;

    /// <summary>压缩触发水位的默认百分比：占模型窗口的比例（80 即 80%）。</summary>
    public const int DefaultCompactionTriggerPercent = 80;

    /// <summary>允许的最小触发水位：再小会让压缩过于频繁、历史几乎留不住。</summary>
    public const int MinCompactionTriggerPercent = 10;

    /// <summary>允许的最大触发水位：留一点余量给输出，避免请求本身把窗口顶满。</summary>
    public const int MaxCompactionTriggerPercent = 95;

    [Display(Name = "子代理最大嵌套深度", GroupName = "对话与 AI", Order = 50)]
    [Range(0, 8)]
    [Description("子代理最大嵌套深度：子代理再创建子代理时超过此深度将被拒绝")]
    public int MaxSubagentDepth { get; set; } = 2;

    [ObservableProperty]
    [Display(Name = "历史保留轮数", GroupName = "对话与 AI", Order = 60)]
    [Range(1, 10000)]
    [Description("上下文压缩失败时的兜底（用户提问轮数）：丢弃较早历史只保留这么多轮；正常压缩按 token 预算保留，与轮数无关")]
    public partial int HistoryKeepTurns { get; set; } = 30;

    [ObservableProperty]
    [Description("已停用的技能名称（未列出的技能默认启用；技能自动从当前工作区与家目录下的 .agents/skills、.souffle/skills 读取）")]
    public partial List<string> DisabledSkills { get; set; } = [];

    [ObservableProperty]
    [Description("已停用的插件 id（未列出的插件默认启用；插件从应用目录 plugins 与家目录 .souffle/plugins 读取）")]
    public partial List<string> DisabledPlugins { get; set; } = [];

    [ObservableProperty]
    [Description("历史工作区路径列表（对话窗口底部的工作区切换记录，可删除）")]
    public partial List<string> WorkspacePaths { get; set; } = [];

    [ObservableProperty]
    [Description("当前激活的工作区路径；为空表示默认工作区（文档文件夹/SoufflePet/default-workspace），工具相对路径、命令执行与 AGENTS.md 均以此为准")]
    public partial string ActiveWorkspacePath { get; set; } = string.Empty;

    [ObservableProperty]
    [Description("工作区显示名称（键为工作区全路径；仅影响界面展示，不改动磁盘目录）")]
    public partial Dictionary<string, string> WorkspaceNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>工作区展示名：优先取自定义名称，没有则回落到目录名。</summary>
    public string WorkspaceDisplayName(string fullPath)
    {
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var entry in WorkspaceNames)
        {
            if (string.IsNullOrWhiteSpace(entry.Value)) continue;
            var key = entry.Key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(key, trimmed, StringComparison.OrdinalIgnoreCase)) return entry.Value.Trim();
        }

        var name = Path.GetFileName(trimmed);
        return name.Length > 0 ? name : fullPath;
    }

    // ===== React UI =====

    [ObservableProperty]
    [Description("React UI 的强调色（#RRGGBB；为空时使用默认琥珀色，跟随系统开启时以系统强调色为准）")]
    public partial string UiAccentColor { get; set; } = string.Empty;

    [ObservableProperty]
    [Description("React UI 是否跟随 Windows 系统强调色（开启后忽略 UiAccentColor）")]
    public partial bool UiAccentFollowSystem { get; set; }

    [ObservableProperty]
    [Description("React UI 外观模式：dark / light / system（system 跟随 Windows 应用主题）")]
    public partial string UiThemeMode { get; set; } = "dark";

    /// <summary>壁纸默认不透明度：越低主题底色越占主导，越高壁纸越明显。</summary>
    public const double DefaultBackgroundOpacity = 0.55;

    [ObservableProperty]
    [Description("React UI 壁纸类型：none / image（静态图片）/ video（动态视频），由所选文件扩展名决定")]
    public partial string UiBackgroundType { get; set; } = "none";

    [ObservableProperty]
    [Description("React UI 壁纸文件名：用户数据目录 backgrounds/ 下的文件名（不含路径），为空表示未设置")]
    public partial string UiBackgroundFile { get; set; } = string.Empty;

    [ObservableProperty]
    [Description("React UI 壁纸不透明度（0–1）：壁纸媒体层的显示强度，越低越透出底层主题底色")]
    public partial double UiBackgroundOpacity { get; set; } = DefaultBackgroundOpacity;

    /// <summary>壁纸背景模糊默认值（px）：默认不模糊，壁纸直接由半透明表面透出。</summary>
    public const double DefaultBackgroundBlur = 0d;

    /// <summary>壁纸背景模糊上限（px）：过大时壁纸会完全糊掉，限制到 40。</summary>
    public const double MaxBackgroundBlur = 40d;

    [ObservableProperty]
    [Description("React UI 壁纸背景模糊半径（px，0–40）：作用于壁纸媒体层的模糊半径，0 表示不模糊")]
    public partial double UiBackgroundBlur { get; set; } = DefaultBackgroundBlur;

    [ObservableProperty]
    [Description("React UI 侧栏是否手动收起（跨断点时页面自行决定抽屉/常驻）")]
    public partial bool UiSidebarCollapsed { get; set; }

    [ObservableProperty]
    [Description("React UI 上次打开的会话 id（M4 起用于启动恢复；为空时使用会话索引里的 activeId）")]
    public partial string UiLastSessionId { get; set; } = string.Empty;

    [Description("定时任务列表（触发时把任务内容作为提示词交给桌宠发起一轮对话）")]
    public ObservableCollection<ScheduledTask> ScheduledTasks { get; set; } = [];

    public static SouffleSettings Load()
    {
        if (!File.Exists(SettingsFilePath)) return FallBackLoad();

        try
        {
            var text = File.ReadAllText(SettingsFilePath);
            var settings = JsonSerializer.Deserialize<SouffleSettings>(text) ?? new SouffleSettings();
            settings.Normalize();
            return settings;
        }
        catch (Exception e)
        {
            Log.ForContext<SouffleSettings>().Warning(e, "Failed to load settings");
            return FallBackLoad();
        }
    }

    /// <summary>修正旧配置：称呼为空时回退默认值；仍是默认人设时让其中的称呼跟随 PetName。</summary>
    internal void Normalize()
    {
        if (string.IsNullOrWhiteSpace(PetName)) PetName = DefaultPetName;
        if (ChatSystemPrompt == BuildDefaultChatSystemPrompt(DefaultPetName) && PetName != DefaultPetName)
            ChatSystemPrompt = BuildDefaultChatSystemPrompt(PetName);
        // 列表被改短/清空后旧下标可能越界：回到第一个，避免启动时加载不存在的模型
        if (ActiveLive2DModelIndex < 0 || ActiveLive2DModelIndex >= Live2DModels.Count)
            ActiveLive2DModelIndex = 0;
        // 外观模式只认三个值，判定口径与 ThemeService.ParseMode 一致（忽略大小写与首尾空白）；坏值回到深色
        var themeMode = (UiThemeMode ?? string.Empty).Trim().ToLowerInvariant();
        UiThemeMode = themeMode is "dark" or "light" or "system" ? themeMode : "dark";
        // 壁纸类型只认三值；不透明度夹到 0–1；文件名须为 backgrounds/ 下的单段名称，
        // 越界或文件丢失时回退为不设背景，避免页面拿到 404 或把外部路径登记成 token
        var backgroundType = (UiBackgroundType ?? string.Empty).Trim().ToLowerInvariant();
        UiBackgroundType = backgroundType is "image" or "video" ? backgroundType : "none";
        UiBackgroundOpacity = Math.Clamp(UiBackgroundOpacity, 0d, 1d);
        UiBackgroundBlur = Math.Clamp(UiBackgroundBlur, 0d, MaxBackgroundBlur);
        if (UiBackgroundType == "none")
        {
            UiBackgroundFile = string.Empty;
        }
        else if (SoufflePaths.ResolveBackgroundFile(UiBackgroundFile) is not { } backgroundFile
                 || !File.Exists(backgroundFile))
        {
            UiBackgroundType = "none";
            UiBackgroundFile = string.Empty;
        }
        // 压缩失败的兜底：至少要保留 1 轮，否则丢弃后请求里连提问都没有
        if (HistoryKeepTurns < 1) HistoryKeepTurns = 1;
        // 推理强度只认三档，坏值与旧配置回落到默认的「高」
        ChatReasoningEffort = ReasoningEffortLevels.Normalize(ChatReasoningEffort);
        // 上下文窗口：太小会让压缩每次请求都触发，太大则可能超出实际模型能力
        DefaultContextWindowTokens = Math.Clamp(
            DefaultContextWindowTokens, MinContextWindowTokens, MaxContextWindowTokens);
        // 压缩触发水位：夹到合法区间，避免过小导致每轮都压缩、过大把窗口顶满
        ContextCompactionTriggerPercent = Math.Clamp(
            ContextCompactionTriggerPercent, MinCompactionTriggerPercent, MaxCompactionTriggerPercent);
        // 模型单独设置的窗口同样夹到合法区间；0 仍表示未设置（回落到全局默认值）
        foreach (var provider in ChatProviders)
        foreach (var model in provider.Models)
        {
            if (model.ContextWindowTokens > 0)
                model.ContextWindowTokens = Math.Clamp(
                    model.ContextWindowTokens, MinContextWindowTokens, MaxContextWindowTokens);
        }
        // 辅助模型键：去空、去重、去掉首尾空白，最多保留 MaxAuxiliaryModels 个（顺序即优先级）
        // 配置里写成 null 时按空列表处理，避免 Normalize 抛错导致整份设置被回退成默认值
        AuxiliaryModelKeys = [.. (AuxiliaryModelKeys ?? [])
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(MaxAuxiliaryModels)];
        // 对话模型：按提供商配置展开成对话窗口用的列表
        RebuildChatModels();
    }

    /// <summary>
    /// 按「提供商 → 已启用模型」展开对话窗口的模型选择列表。
    /// 会原地合并：键相同的条目复用原实例并改写字段，避免对话窗口里正在用的选中项被换掉。
    /// </summary>
    public void RebuildChatModels()
    {
        var desired = new List<ChatModelConfig>();
        foreach (var provider in ChatProviders)
        {
            if (!provider.IsEnabled) continue;
            foreach (var model in provider.Models)
            {
                if (!model.IsActive || string.IsNullOrWhiteSpace(model.ModelId)) continue;

                var key = ChatModelConfig.KeyOf(provider.Name, model.ModelId);
                if (desired.Any(m => m.Key == key)) continue;

                desired.Add(new ChatModelConfig
                {
                    Provider = provider.Name,
                    Name = DisplayNameOf(model),
                    ModelId = model.ModelId,
                    BaseUrl = provider.BaseUrl,
                    ApiKey = provider.ApiKey,
                    ContextWindowTokens = model.ContextWindowTokens,
                    SupportsReasoning = model.SupportsReasoning
                });
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var target = desired[i];
            var existing = ChatModels.FirstOrDefault(m => m.Key == target.Key);
            if (existing is null)
            {
                ChatModels.Insert(i, target);
                continue;
            }

            var index = ChatModels.IndexOf(existing);
            if (index != i) ChatModels.Move(index, i);
            existing.Provider = target.Provider;
            existing.Name = target.Name;
            existing.BaseUrl = target.BaseUrl;
            existing.ApiKey = target.ApiKey;
            existing.ContextWindowTokens = target.ContextWindowTokens;
            existing.SupportsReasoning = target.SupportsReasoning;
        }

        while (ChatModels.Count > desired.Count) ChatModels.RemoveAt(ChatModels.Count - 1);

        // 默认模型失效（例如所属提供商被禁用或删除）时落到第一个可用模型，避免留下悬空键
        if (ChatModels.All(model => model.Key != ChatModelKey))
            ChatModelKey = ChatModels.FirstOrDefault()?.Key ?? string.Empty;

        // 辅助模型只能引用当前已启用的模型：提供商改名/删除或模型停用后剔除失效的键
        var validKeys = desired.Select(model => model.Key).ToHashSet(StringComparer.Ordinal);
        AuxiliaryModelKeys = [.. (AuxiliaryModelKeys ?? [])
            .Where(validKeys.Contains)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxAuxiliaryModels)];
    }

    /// <summary>
    /// 校验并写入辅助模型键列表：只接受已启用的模型，去重，最多 <see cref="MaxAuxiliaryModels" /> 个。
    /// 成功返回 null；失败返回给用户看的原因，且不修改现有配置。
    /// </summary>
    public string? TrySetAuxiliaryModels(IEnumerable<string>? keys)
    {
        var desired = new List<string>();
        foreach (var raw in keys ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var key = raw.Trim();
            if (ChatModels.All(model => !string.Equals(model.Key, key, StringComparison.Ordinal)))
                return "辅助模型必须是已启用的对话模型";
            if (desired.Contains(key)) continue;
            if (desired.Count >= MaxAuxiliaryModels)
                return $"辅助模型最多 {MaxAuxiliaryModels} 个";
            desired.Add(key);
        }

        AuxiliaryModelKeys = desired;
        return null;
    }

    /// <summary>提供商改名后同步引用它的模型键：当前选中模型与辅助模型列表都跟着换前缀。</summary>
    public void RenameProvider(string previousName, string provider)
    {
        ChatModelKey = ChatModelConfig.RenameProvider(ChatModelKey, previousName, provider);
        AuxiliaryModelKeys = [.. (AuxiliaryModelKeys ?? [])
            .Select(key => ChatModelConfig.RenameProvider(key, previousName, provider))
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>模型在对话窗口里的显示名：优先取自定义名称，留空时用模型标识。</summary>
    public static string DisplayNameOf(ChatProviderModel model) =>
        string.IsNullOrWhiteSpace(model.Name) ? model.ModelId.Trim() : model.Name.Trim();

    public void Save()
    {
        lock (SaveGate)
        {
            var json = JsonSerializer.Serialize(this, JsonSerializerOptions);
            var path = SettingsFilePath;
            // 首次运行时用户数据目录可能还不存在
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // 临时文件名带进程/线程标记，避免多个实例或杀软扫描时争用同一个 .tmp
            var temp = $"{path}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp";
            try
            {
                File.WriteAllText(temp, json);
                RetryMove(temp, path);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 清理失败不掩盖原异常 */ }
                throw;
            }
        }
    }

    /// <summary>
    /// 原子替换配置文件。目标文件偶尔被杀软/索引器短暂占用，
    /// 重试几次而不是把异常抛给调用方（设置保存失败不应打断用户操作）。
    /// </summary>
    private static void RetryMove(string source, string destination)
    {
        const int attempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < attempts)
            {
                Thread.Sleep(20 * attempt);
            }
            catch (IOException) when (attempt >= attempts)
            {
                // 仍失败时退化为覆盖写：最坏情况是短暂读到半份文件，但不会丢配置
                File.Copy(source, destination, overwrite: true);
                File.Delete(source);
                return;
            }
        }
    }

    private static SouffleSettings FallBackLoad()
    {
        // 首次运行（或配置损坏）：沿用原来的默认模型，用户自行在 SoufflePet.json 里配模型列表
        var defaultSettings = new SouffleSettings();
        defaultSettings.Live2DModels.Add(new Live2DModelConfig { Name = "舒芙蕾", WatermarkPartId = "watermark" });
        defaultSettings.Save();
        return defaultSettings;
    }
}
