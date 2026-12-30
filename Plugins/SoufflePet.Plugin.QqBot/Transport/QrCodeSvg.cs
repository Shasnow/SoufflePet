// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow
//
// QR 编码算法移植自 qrcode-generator（MIT License，Copyright (c) 2009 Kazuhiko Arase）。

using System;
using System.Collections.Generic;
using System.Text;

namespace SoufflePet.Plugins.QqBot.Transport;

/// <summary>
/// 轻量二维码生成器：Byte 模式、纠错等级 M、版本 1~10，输出 SVG 或 data URL。
/// 插件自行生成二维码图片，宿主只需渲染通用 image 节点。
/// </summary>
internal static class QrCodeSvg
{
    private const int MaxVersion = 10;
    private const int Mode8BitByte = 1 << 2;

    private static readonly int[][] AlignmentPositions =
    [
        [],
        [],
        [6, 18],
        [6, 22],
        [6, 26],
        [6, 30],
        [6, 34],
        [6, 22, 38],
        [6, 24, 42],
        [6, 26, 46],
        [6, 28, 50],
    ];

    // 纠错等级 M 的 RS 块表：[块数, 总码字数, 数据码字数] × n
    private static readonly int[][] RsBlockTableM =
    [
        [],
        [1, 26, 16],
        [1, 44, 28],
        [1, 70, 44],
        [2, 50, 32],
        [2, 67, 43],
        [4, 43, 27],
        [4, 49, 31],
        [2, 60, 38, 2, 61, 39],
        [3, 58, 36, 2, 59, 37],
        [4, 69, 43, 1, 70, 44],
    ];

    private static readonly int[] ExpTable = new int[256];
    private static readonly int[] LogTable = new int[256];

    static QrCodeSvg()
    {
        for (var i = 0; i < 8; i++) ExpTable[i] = 1 << i;
        for (var i = 8; i < 256; i++)
            ExpTable[i] = ExpTable[i - 4] ^ ExpTable[i - 5] ^ ExpTable[i - 6] ^ ExpTable[i - 8];
        for (var i = 0; i < 255; i++) LogTable[ExpTable[i]] = i;
    }

    /// <summary>把文本编码成 SVG 二维码，并包装为可放进 image 节点的 data URL。</summary>
    public static string CreateDataUrl(string text)
    {
        var svg = CreateSvg(text);
        return "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
    }

    /// <summary>把文本编码成 SVG 二维码。</summary>
    public static string CreateSvg(string text)
    {
        var matrix = Encode(text);
        var count = matrix.GetLength(0);
        const int cell = 4;
        const int margin = 4;
        var size = count * cell + margin * 2;

        var sb = new StringBuilder();
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(size)
            .Append("\" height=\"").Append(size)
            .Append("\" viewBox=\"0 0 ").Append(size).Append(' ').Append(size)
            .Append("\" shape-rendering=\"crispEdges\">")
            .Append("<rect width=\"100%\" height=\"100%\" fill=\"white\"/>")
            .Append("<path fill=\"black\" d=\"");

        for (var row = 0; row < count; row++)
        {
            var col = 0;
            while (col < count)
            {
                if (!matrix[row, col])
                {
                    col++;
                    continue;
                }

                var start = col;
                while (col < count && matrix[row, col]) col++;
                var run = col - start;
                sb.Append('M').Append(margin + start * cell).Append(' ').Append(margin + row * cell)
                    .Append('h').Append(run * cell)
                    .Append('v').Append(cell)
                    .Append('h').Append(-run * cell)
                    .Append('z');
            }
        }

        sb.Append("\"/></svg>");
        return sb.ToString();
    }

    /// <summary>生成二维码模块矩阵（true 为深色模块）。</summary>
    internal static bool[,] Encode(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var typeNumber = 0;
        for (var type = 1; type <= MaxVersion; type++)
        {
            var rsBlocks = GetRsBlocks(type);
            var totalDataCount = 0;
            foreach (var block in rsBlocks) totalDataCount += block.DataCount;
            var neededBits = 4 + GetLengthInBits(type) + bytes.Length * 8;
            if (neededBits <= totalDataCount * 8)
            {
                typeNumber = type;
                break;
            }
        }

        if (typeNumber == 0) throw new InvalidOperationException("二维码内容过长");

        var data = CreateData(typeNumber, bytes);
        var builder = new QrMatrixBuilder(typeNumber, data);

        var bestPattern = 0;
        var minLostPoint = 0.0;
        for (var i = 0; i < 8; i++)
        {
            builder.Make(test: true, i);
            var lostPoint = builder.GetLostPoint();
            if (i == 0 || minLostPoint > lostPoint)
            {
                minLostPoint = lostPoint;
                bestPattern = i;
            }
        }

        builder.Make(test: false, bestPattern);
        var count = builder.ModuleCount;
        var result = new bool[count, count];
        for (var row = 0; row < count; row++)
            for (var col = 0; col < count; col++)
                result[row, col] = builder.IsDark(row, col);
        return result;
    }

    private static int GetLengthInBits(int typeNumber) => typeNumber < 10 ? 8 : 16;

    private static List<RsBlock> GetRsBlocks(int typeNumber)
    {
        var table = RsBlockTableM[typeNumber];
        var blocks = new List<RsBlock>();
        for (var i = 0; i < table.Length; i += 3)
        {
            var count = table[i];
            var total = table[i + 1];
            var data = table[i + 2];
            for (var j = 0; j < count; j++) blocks.Add(new RsBlock(total, data));
        }

        return blocks;
    }

    private static int[] CreateData(int typeNumber, byte[] bytes)
    {
        var rsBlocks = GetRsBlocks(typeNumber);
        var buffer = new BitBuffer();
        buffer.Put(Mode8BitByte, 4);
        buffer.Put(bytes.Length, GetLengthInBits(typeNumber));
        foreach (var b in bytes) buffer.Put(b, 8);

        var totalDataCount = 0;
        foreach (var block in rsBlocks) totalDataCount += block.DataCount;
        if (buffer.Length > totalDataCount * 8) throw new InvalidOperationException("二维码内容过长");

        if (buffer.Length + 4 <= totalDataCount * 8) buffer.Put(0, 4);
        while (buffer.Length % 8 != 0) buffer.PutBit(false);

        while (true)
        {
            if (buffer.Length >= totalDataCount * 8) break;
            buffer.Put(0xEC, 8);
            if (buffer.Length >= totalDataCount * 8) break;
            buffer.Put(0x11, 8);
        }

        return CreateBytes(buffer, rsBlocks);
    }

    private static int[] CreateBytes(BitBuffer buffer, List<RsBlock> rsBlocks)
    {
        var offset = 0;
        var maxDcCount = 0;
        var maxEcCount = 0;
        var dcdata = new int[rsBlocks.Count][];
        var ecdata = new int[rsBlocks.Count][];

        for (var r = 0; r < rsBlocks.Count; r++)
        {
            var dcCount = rsBlocks[r].DataCount;
            var ecCount = rsBlocks[r].TotalCount - dcCount;
            maxDcCount = Math.Max(maxDcCount, dcCount);
            maxEcCount = Math.Max(maxEcCount, ecCount);

            dcdata[r] = new int[dcCount];
            for (var i = 0; i < dcCount; i++) dcdata[r][i] = 0xFF & buffer.GetBuffer()[i + offset];
            offset += dcCount;

            var rsPoly = GetErrorCorrectPolynomial(ecCount);
            var rawPoly = new Poly(dcdata[r], rsPoly.Length - 1);
            var modPoly = rawPoly.Mod(rsPoly);
            ecdata[r] = new int[rsPoly.Length - 1];
            for (var i = 0; i < ecdata[r].Length; i++)
            {
                var modIndex = i + modPoly.Length - ecdata[r].Length;
                ecdata[r][i] = modIndex >= 0 ? modPoly.At(modIndex) : 0;
            }
        }

        var totalCodeCount = 0;
        foreach (var block in rsBlocks) totalCodeCount += block.TotalCount;

        var data = new int[totalCodeCount];
        var index = 0;
        for (var i = 0; i < maxDcCount; i++)
            for (var r = 0; r < rsBlocks.Count; r++)
                if (i < dcdata[r].Length) data[index++] = dcdata[r][i];
        for (var i = 0; i < maxEcCount; i++)
            for (var r = 0; r < rsBlocks.Count; r++)
                if (i < ecdata[r].Length) data[index++] = ecdata[r][i];

        return data;
    }

    private static Poly GetErrorCorrectPolynomial(int errorCorrectLength)
    {
        var a = new Poly([1], 0);
        for (var i = 0; i < errorCorrectLength; i++)
            a = a.Multiply(new Poly([1, Gexp(i)], 0));
        return a;
    }

    private static int Gexp(int n)
    {
        while (n < 0) n += 255;
        while (n >= 256) n -= 255;
        return ExpTable[n];
    }

    private static int Glog(int n) => LogTable[n];

    private readonly record struct RsBlock(int TotalCount, int DataCount);

    private sealed class BitBuffer
    {
        private readonly List<byte> _buffer = [];
        private int _length;

        public int Length => _length;

        public IReadOnlyList<byte> GetBuffer() => _buffer;

        public void Put(int num, int length)
        {
            for (var i = 0; i < length; i++)
                PutBit(((num >> (length - i - 1)) & 1) == 1);
        }

        public void PutBit(bool bit)
        {
            var bufIndex = _length / 8;
            if (_buffer.Count <= bufIndex) _buffer.Add(0);
            if (bit) _buffer[bufIndex] |= (byte)(0x80 >> (_length % 8));
            _length++;
        }
    }

    private sealed class Poly
    {
        private readonly int[] _num;

        public Poly(int[] num, int shift)
        {
            var offset = 0;
            while (offset < num.Length && num[offset] == 0) offset++;
            _num = new int[num.Length - offset + shift];
            for (var i = 0; i < num.Length - offset; i++) _num[i] = num[offset + i];
        }

        public int Length => _num.Length;

        public int At(int index) => _num[index];

        public Poly Multiply(Poly e)
        {
            var num = new int[Length + e.Length - 1];
            for (var i = 0; i < Length; i++)
                for (var j = 0; j < e.Length; j++)
                    num[i + j] ^= Gexp(Glog(At(i)) + Glog(e.At(j)));
            return new Poly(num, 0);
        }

        public Poly Mod(Poly e)
        {
            if (Length - e.Length < 0) return this;

            var ratio = Glog(At(0)) - Glog(e.At(0));
            var num = new int[Length];
            for (var i = 0; i < Length; i++) num[i] = At(i);
            for (var i = 0; i < e.Length; i++) num[i] ^= Gexp(Glog(e.At(i)) + ratio);
            return new Poly(num, 0).Mod(e);
        }
    }

    private sealed class QrMatrixBuilder
    {
        private readonly int _typeNumber;
        private readonly int _moduleCount;
        private readonly int[] _data;
        private int[,] _modules = new int[0, 0];

        public QrMatrixBuilder(int typeNumber, int[] data)
        {
            _typeNumber = typeNumber;
            _data = data;
            _moduleCount = typeNumber * 4 + 17;
        }

        public int ModuleCount => _moduleCount;

        public bool IsDark(int row, int col) => _modules[row, col] == 1;

        public void Make(bool test, int maskPattern)
        {
            _modules = new int[_moduleCount, _moduleCount];
            for (var r = 0; r < _moduleCount; r++)
                for (var c = 0; c < _moduleCount; c++)
                    _modules[r, c] = -1;

            SetupPositionProbePattern(0, 0);
            SetupPositionProbePattern(_moduleCount - 7, 0);
            SetupPositionProbePattern(0, _moduleCount - 7);
            SetupPositionAdjustPattern();
            SetupTimingPattern();
            SetupTypeInfo(test, maskPattern);
            if (_typeNumber >= 7) SetupTypeNumber(test);
            MapData(_data, maskPattern);
        }

        public double GetLostPoint()
        {
            var lostPoint = 0.0;

            // LEVEL1：3×3 邻域同色模块过多
            for (var row = 0; row < _moduleCount; row++)
            {
                for (var col = 0; col < _moduleCount; col++)
                {
                    var sameCount = 0;
                    var dark = IsDark(row, col);
                    for (var r = -1; r <= 1; r++)
                    {
                        if (row + r < 0 || row + r >= _moduleCount) continue;
                        for (var c = -1; c <= 1; c++)
                        {
                            if (col + c < 0 || col + c >= _moduleCount) continue;
                            if (r == 0 && c == 0) continue;
                            if (dark == IsDark(row + r, col + c)) sameCount++;
                        }
                    }

                    if (sameCount > 5) lostPoint += 3 + sameCount - 5;
                }
            }

            // LEVEL2：2×2 同色块
            for (var row = 0; row < _moduleCount - 1; row++)
            {
                for (var col = 0; col < _moduleCount - 1; col++)
                {
                    var count = 0;
                    if (IsDark(row, col)) count++;
                    if (IsDark(row + 1, col)) count++;
                    if (IsDark(row, col + 1)) count++;
                    if (IsDark(row + 1, col + 1)) count++;
                    if (count == 0 || count == 4) lostPoint += 3;
                }
            }

            // LEVEL3：1:1:3:1:1 定位图形样式的序列
            for (var row = 0; row < _moduleCount; row++)
            {
                for (var col = 0; col < _moduleCount - 6; col++)
                {
                    if (IsDark(row, col)
                        && !IsDark(row, col + 1)
                        && IsDark(row, col + 2)
                        && IsDark(row, col + 3)
                        && IsDark(row, col + 4)
                        && !IsDark(row, col + 5)
                        && IsDark(row, col + 6))
                        lostPoint += 40;
                }
            }

            for (var col = 0; col < _moduleCount; col++)
            {
                for (var row = 0; row < _moduleCount - 6; row++)
                {
                    if (IsDark(row, col)
                        && !IsDark(row + 1, col)
                        && IsDark(row + 2, col)
                        && IsDark(row + 3, col)
                        && IsDark(row + 4, col)
                        && !IsDark(row + 5, col)
                        && IsDark(row + 6, col))
                        lostPoint += 40;
                }
            }

            // LEVEL4：深浅比例
            var darkCount = 0;
            for (var col = 0; col < _moduleCount; col++)
                for (var row = 0; row < _moduleCount; row++)
                    if (IsDark(row, col)) darkCount++;

            var ratio = Math.Abs(100.0 * darkCount / _moduleCount / _moduleCount - 50) / 5;
            lostPoint += ratio * 10;
            return lostPoint;
        }

        private void SetupPositionProbePattern(int row, int col)
        {
            for (var r = -1; r <= 7; r++)
            {
                if (row + r <= -1 || _moduleCount <= row + r) continue;
                for (var c = -1; c <= 7; c++)
                {
                    if (col + c <= -1 || _moduleCount <= col + c) continue;
                    _modules[row + r, col + c] =
                        (0 <= r && r <= 6 && (c == 0 || c == 6))
                        || (0 <= c && c <= 6 && (r == 0 || r == 6))
                        || (2 <= r && r <= 4 && 2 <= c && c <= 4)
                            ? 1
                            : 0;
                }
            }
        }

        private void SetupPositionAdjustPattern()
        {
            var pos = AlignmentPositions[_typeNumber];
            foreach (var row in pos)
            {
                foreach (var col in pos)
                {
                    if (_modules[row, col] != -1) continue;
                    for (var r = -2; r <= 2; r++)
                    {
                        for (var c = -2; c <= 2; c++)
                        {
                            _modules[row + r, col + c] =
                                r == -2 || r == 2 || c == -2 || c == 2 || (r == 0 && c == 0) ? 1 : 0;
                        }
                    }
                }
            }
        }

        private void SetupTimingPattern()
        {
            for (var r = 8; r < _moduleCount - 8; r++)
            {
                if (_modules[r, 6] != -1) continue;
                _modules[r, 6] = r % 2 == 0 ? 1 : 0;
            }

            for (var c = 8; c < _moduleCount - 8; c++)
            {
                if (_modules[6, c] != -1) continue;
                _modules[6, c] = c % 2 == 0 ? 1 : 0;
            }
        }

        private void SetupTypeNumber(bool test)
        {
            var bits = GetBchTypeNumber(_typeNumber);
            for (var i = 0; i < 18; i++)
            {
                var mod = !test && ((bits >> i) & 1) == 1;
                _modules[i / 3, i % 3 + _moduleCount - 8 - 3] = mod ? 1 : 0;
            }

            for (var i = 0; i < 18; i++)
            {
                var mod = !test && ((bits >> i) & 1) == 1;
                _modules[i % 3 + _moduleCount - 8 - 3, i / 3] = mod ? 1 : 0;
            }
        }

        private void SetupTypeInfo(bool test, int maskPattern)
        {
            // 纠错等级 M 的格式位为 0
            var data = (0 << 3) | maskPattern;
            var bits = GetBchTypeInfo(data);

            for (var i = 0; i < 15; i++)
            {
                var mod = !test && ((bits >> i) & 1) == 1;
                if (i < 6) _modules[i, 8] = mod ? 1 : 0;
                else if (i < 8) _modules[i + 1, 8] = mod ? 1 : 0;
                else _modules[_moduleCount - 15 + i, 8] = mod ? 1 : 0;
            }

            for (var i = 0; i < 15; i++)
            {
                var mod = !test && ((bits >> i) & 1) == 1;
                if (i < 8) _modules[8, _moduleCount - i - 1] = mod ? 1 : 0;
                else if (i < 9) _modules[8, 15 - i] = mod ? 1 : 0;
                else _modules[8, 15 - i - 1] = mod ? 1 : 0;
            }

            _modules[_moduleCount - 8, 8] = test ? 0 : 1;
        }

        private void MapData(int[] data, int maskPattern)
        {
            var inc = -1;
            var row = _moduleCount - 1;
            var bitIndex = 7;
            var byteIndex = 0;

            for (var col = _moduleCount - 1; col > 0; col -= 2)
            {
                if (col == 6) col--;

                while (true)
                {
                    for (var c = 0; c < 2; c++)
                    {
                        if (_modules[row, col - c] == -1)
                        {
                            var dark = false;
                            if (byteIndex < data.Length)
                                dark = ((data[byteIndex] >> bitIndex) & 1) == 1;
                            if (Mask(maskPattern, row, col - c)) dark = !dark;
                            _modules[row, col - c] = dark ? 1 : 0;
                            bitIndex--;
                            if (bitIndex == -1)
                            {
                                byteIndex++;
                                bitIndex = 7;
                            }
                        }
                    }

                    row += inc;
                    if (row < 0 || row >= _moduleCount)
                    {
                        row -= inc;
                        inc = -inc;
                        break;
                    }
                }
            }
        }

        private static bool Mask(int pattern, int row, int col) => pattern switch
        {
            0 => (row + col) % 2 == 0,
            1 => row % 2 == 0,
            2 => col % 3 == 0,
            3 => (row + col) % 3 == 0,
            4 => (row / 2 + col / 3) % 2 == 0,
            5 => (row * col) % 2 + (row * col) % 3 == 0,
            6 => ((row * col) % 2 + (row * col) % 3) % 2 == 0,
            7 => ((row * col) % 3 + (row + col) % 2) % 2 == 0,
            _ => false,
        };

        private static int GetBchTypeInfo(int data)
        {
            const int g15 = (1 << 10) | (1 << 8) | (1 << 5) | (1 << 4) | (1 << 2) | (1 << 1) | (1 << 0);
            const int g15Mask = (1 << 14) | (1 << 12) | (1 << 10) | (1 << 4) | (1 << 1);
            var d = data << 10;
            while (GetBchDigit(d) - GetBchDigit(g15) >= 0)
                d ^= g15 << (GetBchDigit(d) - GetBchDigit(g15));
            return ((data << 10) | d) ^ g15Mask;
        }

        private static int GetBchTypeNumber(int data)
        {
            const int g18 = (1 << 12) | (1 << 11) | (1 << 10) | (1 << 9) | (1 << 8) | (1 << 5) | (1 << 2) | (1 << 0);
            var d = data << 12;
            while (GetBchDigit(d) - GetBchDigit(g18) >= 0)
                d ^= g18 << (GetBchDigit(d) - GetBchDigit(g18));
            return (data << 12) | d;
        }

        private static int GetBchDigit(int data)
        {
            var digit = 0;
            while (data != 0)
            {
                digit++;
                data >>= 1;
            }

            return digit;
        }
    }
}
