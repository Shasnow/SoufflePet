// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Shasnow

namespace Live2DCSharpSDK.OpenGL;

/// <summary>
/// Cubism 5 用の汎用レンダーターゲット（FBO + カラーテクスチャ）。
/// マスクバッファ・モデルバッファ・オフスクリーンバッファで共用する。
/// </summary>
public class CubismRenderTarget_OpenGLES2(OpenGLApi gl)
{
    /// <summary>
    /// レンダリングターゲットとしてのアドレス（FBO）
    /// </summary>
    public int RenderTexture { get; private set; }
    /// <summary>
    /// 描画の際使用するテクスチャとしてのアドレス
    /// </summary>
    public int ColorBuffer { get; private set; }

    private int _oldFBO;
    private readonly int[] _oldViewport = new int[4];
    private bool _isColorBufferInherited;

    /// <summary>
    /// Create時に指定された幅
    /// </summary>
    public int BufferWidth { get; private set; }
    /// <summary>
    /// Create時に指定された高さ
    /// </summary>
    public int BufferHeight { get; private set; }

    /// <summary>
    /// 指定の描画ターゲットに向けて描画開始
    /// </summary>
    /// <param name="restoreFBO">0以上の場合、EndDrawでこの値をBindFramebufferする</param>
    public void BeginDraw(int restoreFBO = -1)
    {
        if (RenderTexture == 0)
        {
            return;
        }

        if (restoreFBO < 0)
        {
            gl.GetIntegerv(gl.GL_FRAMEBUFFER_BINDING, out _oldFBO);
        }
        else
        {
            _oldFBO = restoreFBO;
        }

        gl.GetIntegerv(gl.GL_VIEWPORT, _oldViewport);

        gl.BindFramebuffer(gl.GL_FRAMEBUFFER, RenderTexture);
    }

    /// <summary>
    /// 描画終了
    /// </summary>
    public void EndDraw()
    {
        if (RenderTexture == 0)
        {
            return;
        }

        gl.BindFramebuffer(gl.GL_FRAMEBUFFER, _oldFBO);
        gl.Viewport(_oldViewport[0], _oldViewport[1], _oldViewport[2], _oldViewport[3]);
    }

    /// <summary>
    /// レンダリングターゲットのクリア
    /// </summary>
    public void Clear(float r, float g, float b, float a)
    {
        gl.ClearColor(r, g, b, a);
        gl.Clear(gl.GL_COLOR_BUFFER_BIT);
    }

    /// <summary>
    /// レンダーターゲットの作成
    /// </summary>
    public unsafe bool CreateRenderTarget(int displayBufferWidth, int displayBufferHeight, int colorBuffer = 0, bool useLinearFilter = false)
    {
        DestroyRenderTarget();

        if (colorBuffer == 0)
        {
            ColorBuffer = gl.GenTexture();

            gl.BindTexture(gl.GL_TEXTURE_2D, ColorBuffer);
            gl.TexImage2D(gl.GL_TEXTURE_2D, 0, gl.GL_RGBA, displayBufferWidth, displayBufferHeight, 0, gl.GL_RGBA, gl.GL_UNSIGNED_BYTE, 0);
            gl.TexParameteri(gl.GL_TEXTURE_2D, gl.GL_TEXTURE_WRAP_S, gl.GL_CLAMP_TO_EDGE);
            gl.TexParameteri(gl.GL_TEXTURE_2D, gl.GL_TEXTURE_WRAP_T, gl.GL_CLAMP_TO_EDGE);
            // マスクバッファは拡大サンプリングされるため線形補間を使う
            int filter = useLinearFilter ? gl.GL_LINEAR : gl.GL_NEAREST;
            gl.TexParameteri(gl.GL_TEXTURE_2D, gl.GL_TEXTURE_MIN_FILTER, filter);
            gl.TexParameteri(gl.GL_TEXTURE_2D, gl.GL_TEXTURE_MAG_FILTER, filter);
            gl.BindTexture(gl.GL_TEXTURE_2D, 0);

            _isColorBufferInherited = false;
        }
        else
        {
            ColorBuffer = colorBuffer;
            _isColorBufferInherited = true;
        }

        gl.GetIntegerv(gl.GL_FRAMEBUFFER_BINDING, out int tmpFramebufferObject);

        int ret = gl.GenFramebuffer();
        gl.BindFramebuffer(gl.GL_FRAMEBUFFER, ret);
        gl.FramebufferTexture2D(gl.GL_FRAMEBUFFER, gl.GL_COLOR_ATTACHMENT0, gl.GL_TEXTURE_2D, ColorBuffer, 0);
        gl.BindFramebuffer(gl.GL_FRAMEBUFFER, tmpFramebufferObject);

        RenderTexture = ret;
        BufferWidth = displayBufferWidth;
        BufferHeight = displayBufferHeight;

        return true;
    }

    /// <summary>
    /// レンダーターゲットの削除
    /// </summary>
    public void DestroyRenderTarget()
    {
        if (!_isColorBufferInherited && ColorBuffer != 0)
        {
            gl.DeleteTexture(ColorBuffer);
            ColorBuffer = 0;
        }

        if (RenderTexture != 0)
        {
            gl.DeleteFramebuffer(RenderTexture);
            RenderTexture = 0;
        }
    }

    /// <summary>
    /// 現在有効かどうか
    /// </summary>
    public bool IsValid()
    {
        return RenderTexture != 0;
    }

    /// <summary>
    /// 旧フレームバッファ
    /// </summary>
    public int OldFBO => _oldFBO;
}
