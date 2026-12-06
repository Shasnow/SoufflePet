// SPDX-License-Identifier: MIT
// Copyright (c) 2024 Coloryr
// Copyright (c) 2026 Shasnow

using Live2DCSharpSDK.Framework.Model;
using Live2DCSharpSDK.Framework.Rendering;
using Live2DCSharpSDK.Framework.Type;

namespace Live2DCSharpSDK.OpenGL;

public class CubismClippingManager_OpenGLES2(OpenGLApi gl) : CubismClippingManager
{
    public override RenderType RenderType => RenderType.OpenGL;

    public override unsafe CubismClippingContext CreateClippingContext(CubismClippingManager manager, CubismModel model,
    int* clippingDrawableIndices, int clipCount)
    {
        return new CubismClippingContext_OpenGLES2(manager, clippingDrawableIndices, clipCount);
    }

    /// <summary>
    /// クリッピングコンテキストを作成する。モデル描画時に実行する。
    /// </summary>
    /// <param name="model">モデルのインスタンス</param>
    /// <param name="renderer">レンダラのインスタンス</param>
    /// <param name="lastFBO">フレームバッファ</param>
    /// <param name="lastViewport">ビューポート</param>
    /// <param name="drawableObjectType">描画オブジェクトの種別</param>
    internal unsafe void SetupClippingContext(CubismModel model, CubismRenderer_OpenGLES2 renderer,
        int lastFBO, int[] lastViewport, CubismRenderer.DrawableObjectType drawableObjectType)
    {
        // 全てのクリッピングを用意する
        // 同じクリップ（複数の場合はまとめて１つのクリップ）を使う場合は１度だけ設定する
        int usingClipCount = 0;
        for (int clipIndex = 0; clipIndex < ClippingContextListForMask.Count; clipIndex++)
        {
            // １つのクリッピングマスクに関して
            var cc = ClippingContextListForMask[clipIndex];

            // このクリップを利用する描画オブジェクト群全体を囲む矩形を計算
            CalcClippedDrawTotalBounds(model, cc!, drawableObjectType);

            if (cc!.IsUsing)
            {
                usingClipCount++; //使用中としてカウント
            }
        }

        if (usingClipCount <= 0)
        {
            return;
        }

        // マスク作成処理
        // 生成したOffscreenSurfaceと同じサイズでビューポートを設定
        gl.Viewport(0, 0, (int)ClippingMaskBufferSize.X, (int)ClippingMaskBufferSize.Y);

        // 後の計算のためにインデックスの最初をセット
        var currentMaskBuffer = GetMaskBuffer(renderer, 0, drawableObjectType);

        // ----- マスク描画処理 -----
        currentMaskBuffer.BeginDraw(lastFBO);

        renderer.PreDraw(); // バッファをクリアする

        // 各マスクのレイアウトを決定していく
        SetupLayoutBounds(usingClipCount);

        // サイズがレンダーテクスチャの枚数と合わない場合は合わせる
        if (ClearedMaskBufferFlags.Count != RenderTextureCount)
        {
            ClearedMaskBufferFlags.Clear();

            for (int i = 0; i < RenderTextureCount; ++i)
            {
                ClearedMaskBufferFlags.Add(false);
            }
        }
        else
        {
            // マスクのクリアフラグを毎フレーム開始時に初期化
            for (int i = 0; i < RenderTextureCount; ++i)
            {
                ClearedMaskBufferFlags[i] = false;
            }
        }

        // 実際にマスクを生成する
        for (int clipIndex = 0; clipIndex < ClippingContextListForMask.Count; clipIndex++)
        {
            // --- 実際に１つのマスクを描く ---
            var clipContext = ClippingContextListForMask[clipIndex];
            RectF allClippedDrawRect = clipContext!.AllClippedDrawRect;
            RectF layoutBoundsOnTex01 = clipContext.LayoutBounds;
            float MARGIN = 0.05f;

            // clipContextに設定したレンダーテクスチャをインデックスで取得
            var clipContextMaskBuffer = GetMaskBuffer(renderer, clipContext.BufferIndex, drawableObjectType);

            // 現在のレンダーターゲットがclipContextのものと異なる場合
            if (currentMaskBuffer != clipContextMaskBuffer)
            {
                currentMaskBuffer.EndDraw();
                currentMaskBuffer = clipContextMaskBuffer;
                currentMaskBuffer.BeginDraw(lastFBO);

                // バッファをクリアする。
                renderer.PreDraw();
            }

            // モデル座標上の矩形を、適宜マージンを付けて使う
            TmpBoundsOnModel.SetRect(allClippedDrawRect);
            TmpBoundsOnModel.Expand(allClippedDrawRect.Width * MARGIN, allClippedDrawRect.Height * MARGIN);
            float scaleX = layoutBoundsOnTex01.Width / TmpBoundsOnModel.Width;
            float scaleY = layoutBoundsOnTex01.Height / TmpBoundsOnModel.Height;

            // マスク生成時に使う行列を求める
            CreateMatrixForMask(false, layoutBoundsOnTex01, scaleX, scaleY);

            clipContext.MatrixForMask.SetMatrix(TmpMatrixForMask.Tr);
            clipContext.MatrixForDraw.SetMatrix(TmpMatrixForDraw.Tr);

            if (drawableObjectType == CubismRenderer.DrawableObjectType.Offscreen)
            {
                // clipContext * mvp^-1
                var invertMvp = renderer.GetMvpMatrix().GetInvert();
                clipContext.MatrixForDraw.MultiplyByMatrix(invertMvp);
            }

            // マスクがクリアされていないなら処理する
            if (!ClearedMaskBufferFlags[clipContext.BufferIndex])
            {
                // マスクをクリアする
                // 1が無効（描かれない）領域、0が有効（描かれる）領域。
                gl.ClearColor(1.0f, 1.0f, 1.0f, 1.0f);
                gl.Clear(gl.GL_COLOR_BUFFER_BIT);
                ClearedMaskBufferFlags[clipContext.BufferIndex] = true;
            }

            // 実際の描画を行う（マスク形状は Drawable のインデックスリスト）
            int clipDrawCount = clipContext.ClippingIdCount;
            for (int i = 0; i < clipDrawCount; i++)
            {
                DrawClipDrawable(model, renderer, clipContext, clipContext.ClippingIdList[i]);
            }
        }

        // --- 後処理 ---
        currentMaskBuffer.EndDraw();
        renderer.ClippingContextBufferForMask = null;
        gl.Viewport(lastViewport[0], lastViewport[1], lastViewport[2], lastViewport[3]);
    }

    private static void DrawClipDrawable(CubismModel model, CubismRenderer_OpenGLES2 renderer,
        CubismClippingContext clipContext, int clipDrawIndex)
    {
        // 頂点情報が更新されておらず、信頼性がない場合は描画をパスする
        if (!model.GetDrawableDynamicFlagVertexPositionsDidChange(clipDrawIndex))
        {
            return;
        }

        renderer.IsCulling = model.GetDrawableCulling(clipDrawIndex);

        // 今回専用の変換を適用して描く
        renderer.ClippingContextBufferForMask = clipContext;

        renderer.DrawMeshOpenGL(model, clipDrawIndex);
    }

    private static CubismRenderTarget_OpenGLES2 GetMaskBuffer(CubismRenderer_OpenGLES2 renderer, int index,
        CubismRenderer.DrawableObjectType drawableObjectType)
    {
        return drawableObjectType == CubismRenderer.DrawableObjectType.Offscreen
            ? renderer.GetOffscreenMaskBuffer(index)
            : renderer.GetDrawableMaskBuffer(index);
    }
}
