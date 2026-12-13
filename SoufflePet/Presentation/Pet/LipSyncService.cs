// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Serilog;

namespace SoufflePet.Presentation.Pet;

/// <summary>口型律动服务抽象（DI 注册用）。</summary>
public interface ILipSyncService : IDisposable
{
    /// <summary>
    /// 开始口型律动：进入 music 状态且桌宠活跃（可见且亮屏）时调用（自动检测命中或手动音乐模式）。
    /// 重复调用无副作用；实际是否开始采集还受 LipSyncEnabled 开关控制。
    /// </summary>
    void Start();

    /// <summary>
    /// 停止口型律动：离开 music 状态或桌宠隐藏/关屏时调用。
    /// 重复调用无副作用；停用即闭嘴并释放音频设备。
    /// </summary>
    void Stop();

    /// <summary>平滑后的音量（0~1），驱动 ParamMouthOpenY；采集线程写、渲染/UI 线程读。</summary>
    float CurrentLevel { get; }

    /// <summary>平滑后的水平宽窄值（-1 收缩 ~ +1 扩张），驱动 ParamMouthForm2。</summary>
    float CurrentWideLevel { get; }
}

/// <summary>
/// 音乐口型律动服务：用 NAudio 的 WASAPI 回环采集（<see cref="WasapiRecorder" />）采集系统正在播放的声音
/// （桌面/耳机里放什么就驱动什么，无需麦克风权限），计算 RMS 音量并做攻击/释放平滑，
/// 输出 0~1 的口型值供渲染侧每帧写入 ParamMouthOpenY。
/// 采集仅在"自动表情处于 music 状态 且 托盘开关开启 且 桌宠活跃（可见且亮屏）"时进行（App 接线），
/// 停用时不占音频设备。
/// </summary>
public sealed class LipSyncService : ILipSyncService
{
    // ==================== 口型律动可调参数 ====================

    /// <summary>自适应基准跟随速度（0~1，每帧采样步进）：越小基准越稳，嘴对整体音量变化越钝；越大基准跟得快、冲击感被削。</summary>
    private const float BaselineAdapt = 0.02f;

    /// <summary>冲击增益（倍）：比值每超出平均 1 倍口型增加的量，越大节拍冲击时张口越猛。</summary>
    private const float MouthGain = 3f;

    /// <summary>基线开度（0~1）：持续播放且响度平稳时的默认微张程度，0=平稳时全闭，1=平稳时全张。</summary>
    private const float BaselineMouth = 0.35f;

    /// <summary>张口攻击系数（0~1，每采样帧步进）：越大张口越快、越跟节拍，但过大嘴会抖。</summary>
    private const float AttackFactor = 0.5f;

    /// <summary>闭口释放系数（0~1，每采样帧步进）：越小闭口越慢越柔和，但过大（接近攻击值）会让开合对比变糊。</summary>
    private const float ReleaseFactor = 0.4f;

    /// <summary>宽窄快包络系数（0~1）：横向嘴型对口型变化的跟随速度。</summary>
    private const float WideFast = 0.45f;

    /// <summary>宽窄慢包络系数（0~1）：横向嘴型的均值参考，越小均值越稳、横向摆幅越明显。</summary>
    private const float WideSlow = 0.08f;

    /// <summary>宽窄增益（倍）：快慢包络差值的放大倍数，越大节拍时横向扩张收缩越夸张。</summary>
    private const float WideGain = 3f;

    private static readonly ILogger Logger = Log.ForContext<LipSyncService>();

    private readonly SouffleSettings _settings;

    /// <summary>
    ///     分析窗口长度：回调先累加到这么长再算一次 RMS。
    /// </summary>
    /// <remarks>
    ///     下面的平滑系数（<see cref="BaselineAdapt" />、<see cref="AttackFactor" /> 等）都是按旧
    ///     <c>WasapiLoopbackCapture</c> 每回调约 60 ms 的节奏调出来的；NAudio 3 的 <c>WasapiRecorder</c>
    ///     默认 10 ms 一块，逐回调平滑等于把跟随速度整体快进 6 倍，口型会跟着音频细节抖。
    ///     实测同一段音乐的 60 fps 口型序列，去掉慢变化后的高频抖动 RMS：逐回调 132‰、聚合 60 ms 49‰。
    /// </remarks>
    private const double AnalysisWindowSeconds = 0.06;

    public LipSyncService(SouffleSettings settings)
    {
        _settings = settings;
        // 开关属性变化（托盘/设置界面等任何写入方）→ 启停采集；持久化由 App 组合根统一处理
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SouffleSettings.LipSyncEnabled)) SyncCapture();
        };
    }

    private WasapiRecorder? _capture;

    // 分析窗口累加器（仅音频线程读写）
    private double _windowSumSquares;
    private int _windowSampleCount;
    private int _windowSampleTarget = 1;

    // 采集线程写、UI/渲染线程读：float 单字段读写原子，无需锁
    private volatile float _level;
    private volatile float _wideLevel;

    /// <inheritdoc />
    public float CurrentLevel => _level;

    /// <inheritdoc />
    public float CurrentWideLevel => _wideLevel;

    // 自适应包络（AGC）：
    // - _slowEnv 缓慢跟随平均响度，作为自适应基准（首帧直接取当前值避免冷启动全张嘴）
    // - 口型跟随"瞬时/平均"比值而非绝对响度：
    //   持续大音量时比值趋于 1 → 嘴保持基线微张（不再锁死 O 型），
    //   节拍冲击时比值冲高 → 大幅张口，静音间隙低于基准 → 闭嘴
    private float _slowEnv;
    private float _fastMouth;
    private float _slowMouth;

    /// <summary>实际是否正在采集（Enabled 且 Active）。</summary>
    private bool _capturing;

    /// <summary>music 状态信号（自动表情事件驱动）：Start/Stop 由 App 组合根按检测状态调用。</summary>
    private bool _musicActive;

    private bool _warnedFail;

    /// <inheritdoc />
    public void Start()
    {
        if (_musicActive) return;
        _musicActive = true;
        SyncCapture();
    }

    /// <inheritdoc />
    public void Stop()
    {
        if (!_musicActive) return;
        _musicActive = false;
        SyncCapture();
    }

    /// <summary>按"开关 且 music 状态"决定是否采集。</summary>
    private void SyncCapture()
    {
        var want = _settings.LipSyncEnabled && _musicActive;
        if (_capturing == want) return;
        _capturing = want;
        if (want) StartCapture();
        else StopCapture();
    }

    private void StartCapture()
    {
        try
        {
            // 采集默认输出设备的回环信号（系统播放的声音）。NAudio 3 用 WasapiRecorderBuilder 组装，
            // 旧的 WasapiLoopbackCapture 已标记过时；共享模式即可，抢占独占设备会被其他播放器拒绝
            _capture = new WasapiRecorderBuilder()
                .WithLoopbackCapture()
                .WithSharedMode()
                .Build();
            // 计数器按"样本"累加，立体声每帧两个样本，所以目标值要乘通道数。
            // 必须在 StartRecording() 之前把窗口目标与累加器配置好：StartRecording 会立即启动采集线程并回调
            // OnDataAvailable，若此刻 target 仍为初值 1、或随后才 ResetWindow，采集线程会与主线程竞态，
            // 导致首个分析窗口用过短窗口提前出帧、或累加样本被清零丢失。Build() 后 WaveFormat 已可用。
            var format = _capture.WaveFormat;
            _windowSampleTarget = Math.Max(1,
                (int)(format.SampleRate * (double)format.Channels * AnalysisWindowSeconds));
            ResetWindow();
            _capture.DataAvailable += OnDataAvailable;
            _capture.StartRecording();
            Logger.Information("lip sync capture started rate={Rate}", format.SampleRate);
        }
        catch (Exception ex)
        {
            // 无输出设备/设备被独占时不抛出，仅记录一次警告并停用
            if (!_warnedFail)
            {
                _warnedFail = true;
                Logger.Warning(ex, "lip sync capture start failed, feature disabled");
            }
            StopCapture();
        }
    }

    private void StopCapture()
    {
        var capture = _capture;
        _capture = null;
        _level = 0f;      // 停用即闭嘴
        _wideLevel = 0f;  // 停用即回中
        _slowEnv = 0f;
        _fastMouth = 0f;
        _slowMouth = 0f;
        ResetWindow();
        if (capture == null) return;
        try
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.StopRecording();
            capture.Dispose();
            Logger.Information("lip sync capture stopped");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "lip sync capture stop failed");
        }
    }

    /// <summary>采集回调（音频线程）：累加到分析窗口，满一个窗口才更新一次口型。</summary>
    private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags,
        long devicePosition, long qpcPosition)
    {
        var capture = _capture;
        if (capture == null) return;

        // 回环拿到的是设备混音格式：实际遇到的是 32 bit IEEE float（封装成 WAVE_FORMAT_EXTENSIBLE），
        // 个别声卡给 16 bit PCM。按位宽分派即可——两者之外（24 bit 等）不驱动口型，避免拿错字节当采样
        var (sumSquares, samples) = capture.WaveFormat.BitsPerSample switch
        {
            32 => SumSquaresOfFloat32(buffer),
            16 => SumSquaresOfPcm16(buffer),
            _ => (-1.0, 0)
        };
        if (samples == 0) return;

        _windowSumSquares += sumSquares;
        _windowSampleCount += samples;
        if (_windowSampleCount < _windowSampleTarget) return;

        var rms = (float)Math.Sqrt(_windowSumSquares / _windowSampleCount);
        ResetWindow();
        UpdateMouth(rms);
    }

    private void ResetWindow()
    {
        _windowSumSquares = 0;
        _windowSampleCount = 0;
    }

    /// <summary>RMS 音量 → 自适应基准 → 攻击/释放平滑 → 写入 _level / _wideLevel。</summary>
    private void UpdateMouth(float rms)
    {
        // 自适应基准：慢包络跟随平均响度（约数秒时间常数，窗口频率约 16 Hz）
        if (_slowEnv <= 0f) _slowEnv = rms; // 首帧即取当前响度，避免冷启动阶段比值爆表
        else _slowEnv += (rms - _slowEnv) * BaselineAdapt;

        // 瞬时/平均比值：1=处于平均响度，>1=节拍冲击，<1=间隙
        var ratio = rms / Math.Max(_slowEnv, 1e-5f);

        // 目标口型：比值=1（持续播放的平均状态）对应 BaselineMouth 基线微张，
        // 冲击按 MouthGain 拉升，间隙降到闭嘴
        var target = Math.Clamp((ratio - 1f) * MouthGain + BaselineMouth, 0f, 1f);

        // 攻击/释放平滑：张口快跟节拍，闭口稍慢避免抖动
        var prev = _level;
        var factor = target > prev ? AttackFactor : ReleaseFactor;
        _level = prev + (target - prev) * factor;

        // 水平宽窄：快包络（跟瞬时口型）- 慢包络（口型均值）
        // 差值放大：冲击瞬间横向扩张，回落到均值以下时收缩，静音回中
        _fastMouth += (target - _fastMouth) * WideFast;
        _slowMouth += (target - _slowMouth) * WideSlow;
        _wideLevel = Math.Clamp((_fastMouth - _slowMouth) * WideGain, -1f, 1f);
    }

    /// <summary>IEEE float 32 采样的平方和与样本数（回环采集的常见格式）。</summary>
    private static (double SumSquares, int Samples) SumSquaresOfFloat32(ReadOnlySpan<byte> buffer)
    {
        var samples = MemoryMarshal.Cast<byte, float>(buffer);
        var sumSquares = 0.0;
        for (var i = 0; i < samples.Length; i++) sumSquares += samples[i] * samples[i];
        return (sumSquares, samples.Length);
    }

    /// <summary>16 bit PCM 采样的平方和与样本数：先归一化到 -1~1，量纲与 float 路径一致。</summary>
    private static (double SumSquares, int Samples) SumSquaresOfPcm16(ReadOnlySpan<byte> buffer)
    {
        var samples = MemoryMarshal.Cast<byte, short>(buffer);
        var sumSquares = 0.0;
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i] / 32768f;
            sumSquares += sample * sample;
        }
        return (sumSquares, samples.Length);
    }

    /// <inheritdoc />
    public void Dispose() => StopCapture();
}
