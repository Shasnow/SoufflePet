// SPDX-License-Identifier: MIT
// Copyright (c) 2024 Coloryr
// Copyright (c) 2026 Shasnow

using System.Numerics;
using System.Runtime.CompilerServices;
using Live2DCSharpSDK.Framework.Core;
using Live2DCSharpSDK.Framework.Math;
using Live2DCSharpSDK.Framework.Model;
using Live2DCSharpSDK.Framework.Type;

namespace Live2DCSharpSDK.Framework.Rendering;

public abstract class CubismClippingManager
{
    public abstract RenderType RenderType { get; }
    public unsafe abstract CubismClippingContext CreateClippingContext(CubismClippingManager manager,
        CubismModel model, int* clippingDrawableIndices, int clipCount);

    /// <summary>
    /// 実験時に1チャンネルの場合は1、RGBだけの場合は3、アルファも含める場合は4
    /// </summary>
    public const int ColorChannelCount = 4;
    /// <summary>
    /// 通常のフレームバッファ1枚あたりのマスク最大数
    /// </summary>
    public const int ClippingMaskMaxCountOnDefault = 36;
    /// <summary>
    /// フレームバッファが2枚以上ある場合のフレームバッファ1枚あたりのマスク最大数
    /// </summary>
    public const int ClippingMaskMaxCountOnMultiRenderTexture = 32;

    /// <summary>
    /// オフスクリーンサーフェイスのアドレス
    /// </summary>
    protected CubismOffscreenSurface CurrentMaskBuffer = null!;
    /// <summary>
    /// マスクのクリアフラグの配列
    /// </summary>
    protected List<bool> ClearedMaskBufferFlags = [];

    protected List<CubismTextureColor> ChannelColors = [];
    /// <summary>
    /// マスク用クリッピングコンテキストのリスト
    /// </summary>
    protected List<CubismClippingContext> ClippingContextListForMask = [];
    /// <summary>
    /// 描画用クリッピングコンテキストのリスト
    /// </summary>
    public List<CubismClippingContext?> ClippingContextListForDraw { get; init; } = [];
    /// <summary>
    /// オフスクリーン用クリッピングコンテキストのリスト
    /// </summary>
    public List<CubismClippingContext?> ClippingContextListForOffscreen { get; init; } = [];
    /// <summary>
    /// クリッピングマスクのバッファサイズ（初期値:256）
    /// </summary>
    public Vector2 ClippingMaskBufferSize { get; private set; }
    /// <summary>
    /// 生成するレンダーテクスチャの枚数
    /// </summary>
    public int RenderTextureCount { get; private set; }

    /// <summary>
    /// マスク計算用の行列
    /// </summary>
    protected CubismMatrix44 TmpMatrix = new();
    /// <summary>
    /// マスク計算用の行列
    /// </summary>
    protected CubismMatrix44 TmpMatrixForMask = new();
    /// <summary>
    /// マスク計算用の行列
    /// </summary>
    protected CubismMatrix44 TmpMatrixForDraw = new();
    /// <summary>
    /// マスク配置計算用の矩形
    /// </summary>
    protected RectF TmpBoundsOnModel = new();

    // 性能优化：Core 的原生数组指针在 Initialize 时缓存一次（模型实例存活期间恒有效），
    // 每帧的 CalcClippedDrawTotalBounds 直接索引，免去逐次穿越 LibraryImport 调用
    //（实测每次调用约 50ns，41 个遮罩组 × 3 次/组即占约 6µs/帧）
    private unsafe int* _drawableVertexCounts;
    private unsafe Vector2** _drawableVertexPositions;

    public CubismClippingManager()
    {
        ClippingMaskBufferSize = new(256, 256);

        ChannelColors.Add(new(1.0f, 0f, 0f, 0f));
        ChannelColors.Add(new(0f, 1.0f, 0f, 0f));
        ChannelColors.Add(new(0f, 0f, 1.0f, 0f));
        ChannelColors.Add(new(0f, 0f, 0f, 1.0f));
    }

    public void Dispose()
    {
        ClippingContextListForDraw.Clear();
        ClippingContextListForOffscreen.Clear();
        ClippingContextListForMask.Clear();
        ChannelColors.Clear();
        ClearedMaskBufferFlags.Clear();
    }

    /// <summary>
    /// マネージャの初期化処理
    /// クリッピングマスクを使う描画オブジェクトの登録を行う
    /// </summary>
    /// <param name="model">モデルのインスタンス</param>
    /// <param name="maskBufferCount">バッファの生成数</param>
    /// <param name="drawableObjectType">描画オブジェクトの種別</param>
    public unsafe void Initialize(CubismModel model, int maskBufferCount, CubismRenderer.DrawableObjectType drawableObjectType = CubismRenderer.DrawableObjectType.Drawable)
    {
        RenderTextureCount = maskBufferCount;

        // 缓存 Core 原生数组指针供每帧的 CalcClippedDrawTotalBounds 直接索引
        //（模型实例的 Model 指针仅在构造时赋值，其内部数组在实例存活期间不迁移）
        _drawableVertexCounts = CubismCore.GetDrawableVertexCounts(model.Model);
        _drawableVertexPositions = CubismCore.GetDrawableVertexPositions(model.Model);

        // レンダーテクスチャのクリアフラグの設定
        for (int i = 0; i < RenderTextureCount; ++i)
        {
            ClearedMaskBufferFlags.Add(false);
        }

        int objectCount;
        int* objectMaskCounts;
        int** objectMasks;
        List<CubismClippingContext?> objectClippingContextList;

        if (drawableObjectType == CubismRenderer.DrawableObjectType.Offscreen)
        {
            objectCount = model.GetOffscreenCount();
            objectMaskCounts = model.GetOffscreenMaskCounts();
            objectMasks = model.GetOffscreenMasks();
            objectClippingContextList = ClippingContextListForOffscreen;
        }
        else
        {
            objectCount = model.GetDrawableCount();
            objectMaskCounts = model.GetDrawableMaskCounts();
            objectMasks = model.GetDrawableMasks();
            objectClippingContextList = ClippingContextListForDraw;
        }

        //クリッピングマスクを使う描画オブジェクトを全て登録する
        //クリッピングマスクは、通常数個程度に限定して使うものとする
        for (int i = 0; i < objectCount; i++)
        {
            if (objectMaskCounts[i] <= 0)
            {
                //クリッピングマスクが使用されていないアートメッシュ（多くの場合使用しない）
                objectClippingContextList.Add(null);
                continue;
            }

            // 既にあるClipContextと同じかチェックする
            var cc = FindSameClip(objectMasks[i], objectMaskCounts[i]);
            if (cc == null)
            {
                // 同一のマスクが存在していない場合は生成する
                cc = CreateClippingContext(this, model, objectMasks[i], objectMaskCounts[i]);
                ClippingContextListForMask.Add(cc);
            }

            if (drawableObjectType == CubismRenderer.DrawableObjectType.Offscreen)
            {
                cc.AddClippedOffscreen(i);
            }
            else
            {
                cc.AddClippedDrawable(i);
            }

            objectClippingContextList.Add(cc);
        }
    }

    /// <summary>
    /// 既にマスクを作っているかを確認。
    /// 作っているようであれば該当するクリッピングマスクのインスタンスを返す。
    /// 作っていなければNULLを返す
    /// </summary>
    /// <param name="drawableMasks">描画オブジェクトをマスクする描画オブジェクトのリスト</param>
    /// <param name="drawableMaskCounts">描画オブジェクトをマスクする描画オブジェクトの数</param>
    /// <returns>該当するクリッピングマスクが存在すればインスタンスを返し、なければNULLを返す。</returns>
    private unsafe CubismClippingContext? FindSameClip(int* drawableMasks, int drawableMaskCounts)
    {
        // 作成済みClippingContextと一致するか確認
        for (int i = 0; i < ClippingContextListForMask.Count; i++)
        {
            var cc = ClippingContextListForMask[i];
            int count = cc.ClippingIdCount;
            if (count != drawableMaskCounts) continue; //個数が違う場合は別物
            int samecount = 0;

            // 同じIDを持つか確認。配列の数が同じなので、一致した個数が同じなら同じ物を持つとする。
            for (int j = 0; j < count; j++)
            {
                int clipId = cc.ClippingIdList[j];
                for (int k = 0; k < count; k++)
                {
                    if (drawableMasks[k] == clipId)
                    {
                        samecount++;
                        break;
                    }
                }
            }
            if (samecount == count)
            {
                return cc;
            }
        }
        return null; //見つからなかった
    }

    /// <summary>
    /// 高精細マスク処理用の行列を計算する
    /// </summary>
    /// <param name="model">モデルのインスタンス</param>
    /// <param name="isRightHanded">処理が右手系であるか</param>
    public void SetupMatrixForHighPrecision(CubismModel model, bool isRightHanded,
        CubismRenderer.DrawableObjectType drawableObjectType = CubismRenderer.DrawableObjectType.Drawable,
        CubismMatrix44? mvp = null)
    {
        // 全てのクリッピングを用意する
        // 同じクリップ（複数の場合はまとめて１つのクリップ）を使う場合は１度だけ設定する
        int usingClipCount = 0;
        for (int clipIndex = 0; clipIndex < ClippingContextListForMask.Count; clipIndex++)
        {
            // １つのクリッピングマスクに関して
            var cc = ClippingContextListForMask[clipIndex];

            // このクリップを利用する描画オブジェクト群全体を囲む矩形を計算
            CalcClippedDrawTotalBounds(model, cc, drawableObjectType);

            if (cc.IsUsing)
            {
                usingClipCount++; //使用中としてカウント
            }
        }

        if (usingClipCount <= 0)
        {
            return;
        }
        // マスク行列作成処理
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
        // 全てのマスクをどの様にレイアウトして描くかを決定し、ClipContext , ClippedDrawContext に記憶する
        for (int clipIndex = 0; clipIndex < ClippingContextListForMask.Count; clipIndex++)
        {
            // --- 実際に１つのマスクを描く ---
            var clipContext = ClippingContextListForMask[clipIndex];
            var allClippedDrawRect = clipContext.AllClippedDrawRect; //このマスクを使う、全ての描画オブジェクトの論理座標上の囲み矩形
            var layoutBoundsOnTex01 = clipContext.LayoutBounds; //この中にマスクを収める
            float MARGIN = 0.05f;
            float scaleX;
            float scaleY;
            float ppu = model.GetPixelsPerUnit();
            float maskPixelWidth = clipContext.Manager.ClippingMaskBufferSize.X;
            float maskPixelHeight = clipContext.Manager.ClippingMaskBufferSize.Y;
            float physicalMaskWidth = layoutBoundsOnTex01.Width * maskPixelWidth;
            float physicalMaskHeight = layoutBoundsOnTex01.Height * maskPixelHeight;

            TmpBoundsOnModel.SetRect(allClippedDrawRect);
            if (TmpBoundsOnModel.Width * ppu > physicalMaskWidth)
            {
                TmpBoundsOnModel.Expand(allClippedDrawRect.Width * MARGIN, 0.0f);
                scaleX = layoutBoundsOnTex01.Width / TmpBoundsOnModel.Width;
            }
            else
            {
                scaleX = ppu / physicalMaskWidth;
            }

            if (TmpBoundsOnModel.Height * ppu > physicalMaskHeight)
            {
                TmpBoundsOnModel.Expand(0.0f, allClippedDrawRect.Height * MARGIN);
                scaleY = layoutBoundsOnTex01.Height / TmpBoundsOnModel.Height;
            }
            else
            {
                scaleY = ppu / physicalMaskHeight;
            }


            // マスク生成時に使う行列を求める
            CreateMatrixForMask(isRightHanded, layoutBoundsOnTex01, scaleX, scaleY);

            clipContext.MatrixForMask.SetMatrix(TmpMatrixForMask.Tr);
            clipContext.MatrixForDraw.SetMatrix(TmpMatrixForDraw.Tr);

            if (drawableObjectType == CubismRenderer.DrawableObjectType.Offscreen && mvp != null)
            {
                // clipContext * mvp^-1
                var invertMvp = mvp.GetInvert();
                clipContext.MatrixForDraw.MultiplyByMatrix(invertMvp);
            }
        }
    }

    /// <summary>
    /// マスク作成・描画用の行列を作成する。
    /// </summary>
    /// <param name="isRightHanded">座標を右手系として扱うかを指定</param>
    /// <param name="layoutBoundsOnTex01">マスクを収める領域</param>
    /// <param name="scaleX">描画オブジェクトの伸縮率</param>
    /// <param name="scaleY">描画オブジェクトの伸縮率</param>
    protected void CreateMatrixForMask(bool isRightHanded, RectF layoutBoundsOnTex01, float scaleX, float scaleY)
    {
        TmpMatrix.LoadIdentity();
        {
            // Layout0..1 を -1..1に変換
            TmpMatrix.TranslateRelative(-1.0f, -1.0f);
            TmpMatrix.ScaleRelative(2.0f, 2.0f);
        }
        {
            // view to Layout0..1
            TmpMatrix.TranslateRelative(layoutBoundsOnTex01.X, layoutBoundsOnTex01.Y); //new = [translate]
            TmpMatrix.ScaleRelative(scaleX, scaleY); //new = [translate][scale]
            TmpMatrix.TranslateRelative(-TmpBoundsOnModel.X, -TmpBoundsOnModel.Y); //new = [translate][scale][translate]
        }
        // tmpMatrixForMask が計算結果
        TmpMatrixForMask.SetMatrix(TmpMatrix.Tr);

        TmpMatrix.LoadIdentity();
        {
            TmpMatrix.TranslateRelative(layoutBoundsOnTex01.X, layoutBoundsOnTex01.Y * (isRightHanded ? -1.0f : 1.0f)); //new = [translate]
            TmpMatrix.ScaleRelative(scaleX, scaleY * (isRightHanded ? -1.0f : 1.0f)); //new = [translate][scale]
            TmpMatrix.TranslateRelative(-TmpBoundsOnModel.X, -TmpBoundsOnModel.Y); //new = [translate][scale][translate]
        }

        TmpMatrixForDraw.SetMatrix(TmpMatrix.Tr);
    }

    /// <summary>
    /// クリッピングコンテキストを配置するレイアウト。
    /// ひとつのレンダーテクスチャを極力いっぱいに使ってマスクをレイアウトする。
    /// マスクグループの数が4以下ならRGBA各チャンネルに１つずつマスクを配置し、5以上6以下ならRGBAを2,2,1,1と配置する。
    /// </summary>
    /// <param name="usingClipCount">配置するクリッピングコンテキストの数</param>
    protected void SetupLayoutBounds(int usingClipCount)
    {
        int useClippingMaskMaxCount = RenderTextureCount <= 1
        ? ClippingMaskMaxCountOnDefault
        : ClippingMaskMaxCountOnMultiRenderTexture * RenderTextureCount;

        if (usingClipCount <= 0 || usingClipCount > useClippingMaskMaxCount)
        {
            if (usingClipCount > useClippingMaskMaxCount)
            {
                // マスクの制限数の警告を出す
                int count = usingClipCount - useClippingMaskMaxCount;
                CubismLog.Error("[Live2D SDK]not supported mask count : %d\n[Details] render texture count: %d\n, mask count : %d"
                    , count, RenderTextureCount, usingClipCount);
            }

            // この場合は一つのマスクターゲットを毎回クリアして使用する
            for (int index = 0; index < ClippingContextListForMask.Count; index++)
            {
                CubismClippingContext cc = ClippingContextListForMask[index];
                cc.LayoutChannelIndex = 0; // どうせ毎回消すので固定で良い
                cc.LayoutBounds.X = 0.0f;
                cc.LayoutBounds.Y = 0.0f;
                cc.LayoutBounds.Width = 1.0f;
                cc.LayoutBounds.Height = 1.0f;
                cc.BufferIndex = 0;
            }
            return;
        }

        // レンダーテクスチャが1枚なら9分割する（最大36枚）
        int layoutCountMaxValue = RenderTextureCount <= 1 ? 9 : 8;

        // ひとつのRenderTextureを極力いっぱいに使ってマスクをレイアウトする
        // マスクグループの数が4以下ならRGBA各チャンネルに１つずつマスクを配置し、5以上6以下ならRGBAを2,2,1,1と配置する
        int countPerSheetDiv = (usingClipCount + RenderTextureCount - 1) / RenderTextureCount; // レンダーテクスチャ1枚あたり何枚割り当てるか（切り上げ）
        int reduceLayoutTextureCount = usingClipCount % RenderTextureCount; // レイアウトの数を1枚減らすレンダーテクスチャの数（この数だけのレンダーテクスチャが対象）

        // RGBAを順番に使っていく
        int divCount = countPerSheetDiv / ColorChannelCount; //１チャンネルに配置する基本のマスク個数
        int modCount = countPerSheetDiv % ColorChannelCount; //余り、この番号のチャンネルまでに１つずつ配分する

        // RGBAそれぞれのチャンネルを用意していく(0:R , 1:G , 2:B, 3:A, )
        int curClipIndex = 0; //順番に設定していく

        for (int renderTextureIndex = 0; renderTextureIndex < RenderTextureCount; renderTextureIndex++)
        {
            for (int channelIndex = 0; channelIndex < ColorChannelCount; channelIndex++)
            {
                // このチャンネルにレイアウトする数
                // NOTE: レイアウト数 = 1チャンネルに配置する基本のマスク + 余りのマスクを置くチャンネルなら1つ追加
                int layoutCount = divCount + (channelIndex < modCount ? 1 : 0);

                // レイアウトの数を1枚減らす場合にそれを行うチャンネルを決定
                // divが0の時は正常なインデックスの範囲内になるように調整
                int checkChannelIndex = modCount + (divCount < 1 ? -1 : 0);

                // 今回が対象のチャンネルかつ、レイアウトの数を1枚減らすレンダーテクスチャが存在する場合
                if (channelIndex == checkChannelIndex && reduceLayoutTextureCount > 0)
                {
                    // 現在のレンダーテクスチャが、対象のレンダーテクスチャであればレイアウトの数を1枚減らす
                    layoutCount -= !(renderTextureIndex < reduceLayoutTextureCount) ? 1 : 0;
                }

                // 分割方法を決定する
                if (layoutCount == 0)
                {
                    // 何もしない
                }
                else if (layoutCount == 1)
                {
                    //全てをそのまま使う
                    var cc = ClippingContextListForMask[curClipIndex++];
                    cc.LayoutChannelIndex = channelIndex;
                    cc.LayoutBounds.X = 0.0f;
                    cc.LayoutBounds.Y = 0.0f;
                    cc.LayoutBounds.Width = 1.0f;
                    cc.LayoutBounds.Height = 1.0f;
                    cc.BufferIndex = renderTextureIndex;
                }
                else if (layoutCount == 2)
                {
                    for (int i = 0; i < layoutCount; i++)
                    {
                        int xpos = i % 2;

                        var cc = ClippingContextListForMask[curClipIndex++];
                        cc.LayoutChannelIndex = channelIndex;

                        cc.LayoutBounds.X = xpos * 0.5f;
                        cc.LayoutBounds.Y = 0.0f;
                        cc.LayoutBounds.Width = 0.5f;
                        cc.LayoutBounds.Height = 1.0f;
                        cc.BufferIndex = renderTextureIndex;
                        //UVを2つに分解して使う
                    }
                }
                else if (layoutCount <= 4)
                {
                    //4分割して使う
                    for (int i = 0; i < layoutCount; i++)
                    {
                        int xpos = i % 2;
                        int ypos = i / 2;

                        var cc = ClippingContextListForMask[curClipIndex++];
                        cc.LayoutChannelIndex = channelIndex;

                        cc.LayoutBounds.X = xpos * 0.5f;
                        cc.LayoutBounds.Y = ypos * 0.5f;
                        cc.LayoutBounds.Width = 0.5f;
                        cc.LayoutBounds.Height = 0.5f;
                        cc.BufferIndex = renderTextureIndex;
                    }
                }
                else if (layoutCount <= layoutCountMaxValue)
                {
                    //9分割して使う
                    for (int i = 0; i < layoutCount; i++)
                    {
                        int xpos = i % 3;
                        int ypos = i / 3;

                        var cc = ClippingContextListForMask[curClipIndex++];
                        cc.LayoutChannelIndex = channelIndex;

                        cc.LayoutBounds.X = xpos / 3.0f;
                        cc.LayoutBounds.Y = ypos / 3.0f;
                        cc.LayoutBounds.Width = 1.0f / 3.0f;
                        cc.LayoutBounds.Height = 1.0f / 3.0f;
                        cc.BufferIndex = renderTextureIndex;
                    }
                }
                // マスクの制限枚数を超えた場合の処理
                else
                {
                    int count = usingClipCount - useClippingMaskMaxCount;

                    // 開発モードの場合は停止させる
                    throw new Exception($"not supported mask count : {count}\n[Details] render texture count: {RenderTextureCount}\n, mask count : {usingClipCount}");
                }
            }
        }
    }

    /// <summary>
    /// マスクされる描画オブジェクト群全体を囲む矩形(モデル座標系)を計算する
    /// </summary>
    /// <param name="model">モデルのインスタンス</param>
    /// <param name="clippingContext">クリッピングマスクのコンテキスト</param>
    protected unsafe void CalcClippedDrawTotalBounds(CubismModel model, CubismClippingContext clippingContext,
        CubismRenderer.DrawableObjectType drawableObjectType = CubismRenderer.DrawableObjectType.Drawable)
    {
        // 被クリッピングマスク（マスクされる描画オブジェクト）の全体の矩形
        float clippedDrawTotalMinX = float.MaxValue, clippedDrawTotalMinY = float.MaxValue;
        float clippedDrawTotalMaxX = float.MinValue, clippedDrawTotalMaxY = float.MinValue;

        // マスクされる描画オブジェクトのインデックスリストを取得
        List<int> clippedList;
        if (drawableObjectType == CubismRenderer.DrawableObjectType.Offscreen)
        {
            clippedList = [];
            for (int i = 0; i < clippingContext.ClippedOffscreenIndexList.Count; ++i)
            {
                CollectOffscreenChildDrawableIndexList(model, clippingContext.ClippedOffscreenIndexList[i], clippedList);
            }
        }
        else
        {
            clippedList = clippingContext.ClippedDrawableIndexList;
        }

        // このマスクが実際に必要か判定する
        // このクリッピングを利用する「描画オブジェクト」がひとつでも使用可能であればマスクを生成する必要がある

        // 性能优化：逐 drawable 调 GetDrawableVertexCount/GetDrawableVertices 每次都要穿过一层
        // LibraryImport 原生调用（约 50ns/次），实测占本方法固定开销大头。这里直接使用
        // Initialize 时缓存的原生数组指针，循环内按索引读取
        int* vertexCounts = _drawableVertexCounts;
        Vector2** vertexPositions = _drawableVertexPositions;

        int clippedDrawCount = clippedList.Count;
        for (int clippedDrawableIndex = 0; clippedDrawableIndex < clippedDrawCount; clippedDrawableIndex++)
        {
            // マスクを使用する描画オブジェクトの描画される矩形を求める
            int drawableIndex = clippedList[clippedDrawableIndex];

            // 注意：此处不可按 IsVisible 跳过不可见对象。该跳过会使遮罩组的
            // IsUsing/usingClipCount/AllClippedDrawRect 与消费端实际绘制判断产生错位，
            // 导致被遮罩部件贴图渲染异常。包围盒必须与原版一致地
            // 纳入组内全部对象，每帧重算本身就是最新状态，无需按可见性过滤
            int drawableVertexCount = vertexCounts[drawableIndex];
            var drawableVertexes = (float*)vertexPositions[drawableIndex];

            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;

            int loop = drawableVertexCount * CubismFramework.VertexStep;
            int pi = CubismFramework.VertexOffset;

            // 向量化路径（System.Numerics.Vector<T>，CLS 合规 API，JIT 自动映射到本机最优指令集）：
            // 交错的 [x,y] 数据无需反交织——偶数 lane 恒为 x、奇数 lane 恒为 y，对整个向量
            // 逐元素 min/max 即可分别累积两个坐标轴的极值，全程无分支。
            // 标量版的 4 个数据相关浮点分支会产生大量分支误预测（实测每顶点约 15 周期），
            // 这是本方法的主要开销来源
            int w = Vector<float>.Count;
            if (loop - pi >= w)
            {
                var minV = new Vector<float>(float.MaxValue);
                var maxV = new Vector<float>(float.MinValue);
                int limit = loop - w + 1;
                for (; pi < limit; pi += w)
                {
                    var v = Unsafe.ReadUnaligned<Vector<float>>(drawableVertexes + pi); // [x0,y0,x1,y1,...]
                    minV = Vector.Min(minV, v);
                    maxV = Vector.Max(maxV, v);
                }
                // 水平归约：偶数 lane 为 x、奇数 lane 为 y；常量索引直接编译为向量提取指令
                //（动态索引提取实测多花约 10µs/帧，因此按硬件向量宽度展开）
                if (w == 8)
                {
                    minX = MathF.Min(MathF.Min(minV[0], minV[2]), MathF.Min(minV[4], minV[6]));
                    minY = MathF.Min(MathF.Min(minV[1], minV[3]), MathF.Min(minV[5], minV[7]));
                    maxX = MathF.Max(MathF.Max(maxV[0], maxV[2]), MathF.Max(maxV[4], maxV[6]));
                    maxY = MathF.Max(MathF.Max(maxV[1], maxV[3]), MathF.Max(maxV[5], maxV[7]));
                }
                else
                {
                    // 非 8 宽度（SSE2=4 / AVX-512=16 等罕见路径）走通用归约
                    for (int k = 0; k < w; k++)
                    {
                        float lo = minV[k], hi = maxV[k];
                        if ((k & 1) == 0)
                        {
                            if (lo < minX) minX = lo;
                            if (hi > maxX) maxX = hi;
                        }
                        else
                        {
                            if (lo < minY) minY = lo;
                            if (hi > maxY) maxY = hi;
                        }
                    }
                }
            }

            // 标量路径：顶点不足以组成一个向量时的兜底（与原实现一致）
            for (; pi < loop; pi += CubismFramework.VertexStep)
            {
                float x = drawableVertexes[pi];
                float y = drawableVertexes[pi + 1];
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
            
            if (minX == float.MaxValue) continue; //有効な点がひとつも取れなかったのでスキップする

            // 全体の矩形に反映
            if (minX < clippedDrawTotalMinX) clippedDrawTotalMinX = minX;
            if (minY < clippedDrawTotalMinY) clippedDrawTotalMinY = minY;
            if (maxX > clippedDrawTotalMaxX) clippedDrawTotalMaxX = maxX;
            if (maxY > clippedDrawTotalMaxY) clippedDrawTotalMaxY = maxY;
        }
        if (clippedDrawTotalMinX == float.MaxValue)
        {
            clippingContext.AllClippedDrawRect.X = 0.0f;
            clippingContext.AllClippedDrawRect.Y = 0.0f;
            clippingContext.AllClippedDrawRect.Width = 0.0f;
            clippingContext.AllClippedDrawRect.Height = 0.0f;
            clippingContext.IsUsing = false;
        }
        else
        {
            clippingContext.IsUsing = true;
            float w = clippedDrawTotalMaxX - clippedDrawTotalMinX;
            float h = clippedDrawTotalMaxY - clippedDrawTotalMinY;
            clippingContext.AllClippedDrawRect.X = clippedDrawTotalMinX;
            clippingContext.AllClippedDrawRect.Y = clippedDrawTotalMinY;
            clippingContext.AllClippedDrawRect.Width = w;
            clippingContext.AllClippedDrawRect.Height = h;
        }
    }

    /// <summary>
    /// オフスクリーン配下の描画オブジェクトを収集する。
    /// オフスクリーンのオーナーパーツに属する（子パーツ含む）Drawable を列挙する。
    /// </summary>
    protected unsafe void CollectOffscreenChildDrawableIndexList(CubismModel model, int offscreenIndex, List<int> childDrawableIndexList)
    {
        int ownerIndex = model.GetOffscreenOwnerIndices()[offscreenIndex];
        if (ownerIndex == CubismModel.CubismNoIndex_Parent)
        {
            return;
        }

        int drawableCount = model.GetDrawableCount();
        for (int drawableIndex = 0; drawableIndex < drawableCount; ++drawableIndex)
        {
            int partIndex = model.GetDrawableParentPartIndex(drawableIndex);
            while (partIndex != CubismModel.CubismNoIndex_Parent)
            {
                if (partIndex == ownerIndex)
                {
                    childDrawableIndexList.Add(drawableIndex);
                    break;
                }
                partIndex = model.GetPartParentPartIndex(partIndex);
            }
        }
    }

    /// <summary>
    /// カラーチャンネル(RGBA)のフラグを取得する
    /// </summary>
    /// <param name="channelNo">カラーチャンネル(RGBA)の番号(0:R , 1:G , 2:B, 3:A)</param>
    /// <returns></returns>
    public CubismTextureColor GetChannelFlagAsColor(int channelNo)
    {
        return ChannelColors[channelNo];
    }

    /// <summary>
    /// クリッピングマスクバッファのサイズを設定する
    /// </summary>
    /// <param name="width">クリッピングマスクバッファのサイズ</param>
    /// <param name="height">クリッピングマスクバッファのサイズ</param>
    public void SetClippingMaskBufferSize(float width, float height)
    {
        ClippingMaskBufferSize = new Vector2(width, height);
    }
}
