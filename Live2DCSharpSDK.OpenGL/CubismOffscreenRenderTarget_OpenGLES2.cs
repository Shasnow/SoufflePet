// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Shasnow

namespace Live2DCSharpSDK.OpenGL;

/// <summary>
/// Cubism 5 のオフスクリーンレンダーターゲット。
/// パーツ単位のオフスクリーン描画に使用する。
/// </summary>
public class CubismOffscreenRenderTarget_OpenGLES2(OpenGLApi gl)
{
    /// <summary>
    /// レンダーターゲット
    /// </summary>
    public CubismRenderTarget_OpenGLES2 RenderTarget { get; } = new(gl);

    /// <summary>
    /// 親パーツのオフスクリーン
    /// </summary>
    public CubismOffscreenRenderTarget_OpenGLES2? ParentPartOffscreen { get; private set; }
    /// <summary>
    /// 以前のオフスクリーン（描画先の復帰用）
    /// </summary>
    public CubismOffscreenRenderTarget_OpenGLES2? OldOffscreen { get; private set; }

    /// <summary>
    /// オフスクリーンのインデックス
    /// </summary>
    public int OffscreenIndex { get; private set; }

    public void SetOffscreenIndex(int index)
    {
        OffscreenIndex = index;
    }

    public void SetParentPartOffscreen(CubismOffscreenRenderTarget_OpenGLES2? parent)
    {
        ParentPartOffscreen = parent;
    }

    public void SetOldOffscreen(CubismOffscreenRenderTarget_OpenGLES2? old)
    {
        OldOffscreen = old;
    }

    /// <summary>
    /// 指定サイズのレンダーターゲットを準備する
    /// </summary>
    public void SetOffscreenRenderTarget(int width, int height)
    {
        if (!RenderTarget.IsValid() ||
            RenderTarget.BufferWidth != width ||
            RenderTarget.BufferHeight != height)
        {
            RenderTarget.CreateRenderTarget(width, height);
        }
    }

    /// <summary>
    /// オフスクリーンテクスチャの使用を終了する
    /// </summary>
    public void StopUsingRenderTexture()
    {
    }

    /// <summary>
    /// レンダーターゲットを破棄する
    /// </summary>
    public void Destroy()
    {
        RenderTarget.DestroyRenderTarget();
    }
}
