// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;

namespace SoufflePet.Presentation.Windows;

/// <summary>桌宠窗口的托盘菜单操作接口（由原生桌宠窗口实现）。</summary>
public interface IPetWindow
{
    void ToggleVisible();
    void ResetModel();

    /// <summary>
    /// 桌宠是否处于活跃状态（窗口可见 且 屏幕亮）：隐藏或关屏时为 false。
    /// 自动表情检测、手柄轮询、口型采集都只应在此状态下运行。
    /// </summary>
    bool IsActive { get; }

    /// <summary>
    /// 活跃状态变化（显示/隐藏、亮屏/关屏）：组合根据此启停后台的检测与采集服务，
    /// 避免桌宠隐藏后仍在后台监听进程/窗口、读取手柄或占用音频设备。
    /// </summary>
    event Action? ActiveChanged;

    /// <summary>
    /// 按设置里的当前模型下标重新加载 Live2D 模型：切换模型、导入/移除模型后调用。
    /// 窗口在渲染线程完成「卸载旧模型 → 加载新模型」。
    /// </summary>
    void ReloadModel();

    /// <summary>自动表情联动：传表情名切换，传 null 恢复默认（无表情）。</summary>
    void SetExpression(string? name);

    /// <summary>当前正在显示的表情名（null = 默认状态/尚未确定）。</summary>
    string? CurrentExpression { get; }

    /// <summary>目光跟随开关：关闭时视线回正并停止跟随光标。</summary>
    void SetGazeFollow(bool enabled);

    /// <summary>帧率显示开关：窗口右上角帧率叠加层的显示与否。</summary>
    void SetFpsVisible(bool visible);

    /// <summary>
    /// 输入联动：开启后把手柄/键鼠输入写进模型的摇杆与按键参数。
    /// 只在模型显示手柄时开启（自动表情命中游戏，或托盘手动开启手柄模式）；
    /// 实际轮询还要求窗口处于活跃状态，隐藏/关屏时由组合根停止输入服务。
    /// </summary>
    void SetGamepadEnabled(bool enabled);

    /// <summary>
    /// 显示器电源状态（true=亮屏，false=屏关闭）：关屏时停止渲染与输入轮询，
    /// 并由组合根据 <see cref="ActiveChanged" /> 停掉后台的检测与采集；亮屏恢复。
    /// </summary>
    void SetDisplayPower(bool on);

    void ExitForShutdown();
}
