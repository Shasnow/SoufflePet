// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Shasnow

using Live2DCSharpSDK.Framework.Core;

namespace Live2DCSharpSDK.Framework.Rendering;

/// <summary>
/// Cubism 5 のブレンドモード。
/// Core から取得したパック済みの値（下位 8bit: カラー、上位 8bit: アルファ）を保持する。
/// </summary>
public class CsmBlendMode
{
    /// <summary>
    /// カラーブレンドタイプ
    /// </summary>
    public int ColorBlendType { get; private set; } = CsmEnum.CsmColorBlendType_Normal;
    /// <summary>
    /// アルファブレンドタイプ
    /// </summary>
    public int AlphaBlendType { get; private set; } = CsmEnum.CsmAlphaBlendType_Over;

    public CsmBlendMode()
    {
    }

    public CsmBlendMode(int blendMode)
    {
        SetBlendMode(blendMode);
    }

    /// <summary>
    /// Core のパック済みブレンドモード値を設定する。
    /// </summary>
    public void SetBlendMode(int blendMode)
    {
        ColorBlendType = blendMode & 0xFF;
        AlphaBlendType = (blendMode >> 8) & 0xFF;
    }
}
