// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SoufflePet.Plugins.QqBot.Transport;

namespace SoufflePet.Plugins.Tests;

public sealed class QqBotQrConnectTests
{
    [Fact]
    public void DecryptSecret_decrypts_aes_gcm_payload()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var plain = Encoding.UTF8.GetBytes("secret-value-123");
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, plain, cipher, tag);

        var blob = new byte[12 + cipher.Length + 16];
        nonce.CopyTo(blob, 0);
        cipher.CopyTo(blob, 12);
        tag.CopyTo(blob, 12 + cipher.Length);

        var decrypted = QqQrConnectClient.DecryptSecret(
            Convert.ToBase64String(blob),
            Convert.ToBase64String(key));

        Assert.Equal("secret-value-123", decrypted);
    }

    [Fact]
    public void DecryptSecret_rejects_wrong_key()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var plain = Encoding.UTF8.GetBytes("secret-value-123");
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, plain, cipher, tag);

        var blob = new byte[12 + cipher.Length + 16];
        nonce.CopyTo(blob, 0);
        cipher.CopyTo(blob, 12);
        tag.CopyTo(blob, 12 + cipher.Length);

        Assert.ThrowsAny<CryptographicException>(() => QqQrConnectClient.DecryptSecret(
            Convert.ToBase64String(blob),
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
    }

    [Fact]
    public void QrCodeSvg_matches_reference_matrix()
    {
        var matrix = QrCodeSvg.Encode("HELLO");
        var expected = new[]
        {
            "111111100001001111111",
            "100000100010101000001",
            "101110101100001011101",
            "101110101010101011101",
            "101110101100101011101",
            "100000101111001000001",
            "111111101010101111111",
            "000000001100000000000",
            "101111100011001111100",
            "011011010111111001100",
            "001111101000101101110",
            "011010000111111001100",
            "010111111000100100101",
            "000000001010100101000",
            "111111100111010010110",
            "100000101010000111110",
            "101110101101010010110",
            "101110101101111101000",
            "101110101100101100100",
            "100000100111111011100",
            "111111101100100010110",
        };

        Assert.Equal(expected.Length, matrix.GetLength(0));
        for (var row = 0; row < expected.Length; row++)
        {
            for (var col = 0; col < expected.Length; col++)
            {
                Assert.Equal(expected[row][col] == '1', matrix[row, col]);
            }
        }
    }

    [Fact]
    public void QrCodeSvg_creates_svg_data_url()
    {
        var dataUrl = QrCodeSvg.CreateDataUrl("https://q.qq.com/qqbot/openclaw/connect.html?task_id=abc");

        Assert.StartsWith("data:image/svg+xml;base64,", dataUrl);
        var svg = Encoding.UTF8.GetString(Convert.FromBase64String(dataUrl["data:image/svg+xml;base64,".Length..]));
        Assert.Contains("<svg", svg);
        Assert.Contains("<path", svg);
    }

    [Fact]
    public void QrCodeSvg_rejects_too_long_content()
    {
        Assert.Throws<InvalidOperationException>(() => QrCodeSvg.CreateDataUrl(new string('a', 300)));
    }

    [Fact]
    public void QqApiClient_releases_resources_on_dispose()
    {
        IDisposable client = new QqApiClient("app-id", "secret", "https://api.sgroup.qq.com", NullLogger.Instance);
        client.Dispose();
    }

    [Fact]
    public void BuildConnectUrl_contains_task_and_source()
    {
        using var http = new HttpClient();
        var client = new QqQrConnectClient(http, NullLogger.Instance);

        var url = client.BuildConnectUrl("task-1", "soufflepet");

        Assert.Equal(
            "https://q.qq.com/qqbot/openclaw/connect.html?task_id=task-1&source=soufflepet&_wv=2",
            url);
    }
}
