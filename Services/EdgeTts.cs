using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace ExamMode.Services;

/// <summary>
/// 微软 Edge「大声朗读」在线语音（EdgeTTS）的内置客户端。
/// 不依赖 ClassIsland 宿主的语音设置，也不依赖 Python / 外部程序：直接走 Edge 的 WebSocket 合成接口，返回 MP3 字节。
/// 与宿主语音服务、Windows SAPI 并列，由 <see cref="SpeechControl"/> 统一调度，并在失败时自动降级。
/// </summary>
internal static class EdgeTts
{
    public const string DefaultVoice = "zh-CN-XiaoxiaoNeural";
    private const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    private const string ChromiumFullVersion = "143.0.3650.75";
    private const string ChromiumMajor = "143";
    private const string Host = "speech.platform.bing.com/consumer/speech/synthesize/readaloud";

    /// <summary>常用中文声线（Edge 在线 Neural 声线）。第一项为默认。</summary>
    public static readonly (string Id, string Name)[] Voices =
    [
        ("zh-CN-XiaoxiaoNeural", "晓晓（女 · 温暖自然，推荐）"),
        ("zh-CN-XiaoyiNeural", "晓伊（女 · 活泼）"),
        ("zh-CN-YunxiNeural", "云希（男 · 阳光少年）"),
        ("zh-CN-YunjianNeural", "云健（男 · 沉稳播报）"),
        ("zh-CN-YunyangNeural", "云扬（男 · 新闻播音）"),
        ("zh-CN-YunxiaNeural", "云夏（男 · 少年）"),
        ("zh-CN-liaoning-XiaobeiNeural", "晓北（女 · 东北话）"),
        ("zh-CN-shaanxi-XiaoniNeural", "晓妮（女 · 陕西话）"),
        ("zh-HK-HiuMaanNeural", "曉曼（女 · 粤语）"),
        ("zh-TW-HsiaoChenNeural", "曉臻（女 · 台湾国语）"),
        ("en-US-AriaNeural", "Aria（女 · English）"),
        ("en-GB-SoniaNeural", "Sonia（女 · British English）")
    ];

    // ───────────────────────── Sec-MS-GEC（DRM）令牌 ─────────────────────────
    // 微软在 2025 年起对该接口启用 v2 令牌（"2-<Chromium 版本>"）。算法为 edge-tts 项目公开逆向的实现，逐行移植。

    private static double _clockSkewSeconds;

    private static readonly uint[] Sha256Initial = [0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19];
    private static readonly uint[] Sha256State = [0xFD9FBEA2, 0x91243CE7, 0xBE499094, 0xCD2E1E0A, 0x6C006F49, 0x04BD35AB, 0xFEB0A7E4, 0x03EFFBD2];
    private static readonly uint[] Sha256Schedule =
        [0xEB24BF9E, 0x1558691F, 0xA0C09EE2, 0x0CFA32BA, 0xA622EE8C, 0xD1DD9491, 0xC0DD25A0, 0xF9E70AB6, 0xF0C31573, 0x7058CE4E, 0x7188E606, 0x00E5AB33, 0xD258B060, 0x72766564];
    private static readonly uint[] RoundConstants =
    [
        0x428A2F98, 0x71374491, 0xB5C0FBCF, 0xE9B5DBA5, 0x3956C25B, 0x59F111F1, 0x923F82A4, 0xAB1C5ED5, 0xD807AA98, 0x12835B01, 0x243185BE, 0x550C7DC3, 0x72BE5D74, 0x80DEB1FE, 0x9BDC06A7, 0xC19BF174,
        0xE49B69C1, 0xEFBE4786, 0x0FC19DC6, 0x240CA1CC, 0x2DE92C6F, 0x4A7484AA, 0x5CB0A9DC, 0x76F988DA, 0x983E5152, 0xA831C66D, 0xB00327C8, 0xBF597FC7, 0xC6E00BF3, 0xD5A79147, 0x06CA6351, 0x14292967,
        0x27B70A85, 0x2E1B2138, 0x4D2C6DFC, 0x53380D13, 0x650A7354, 0x766A0ABB, 0x81C2C92E, 0x92722C85, 0xA2BFE8A1, 0xA81A664B, 0xC24B8B70, 0xC76C51A3, 0xD192E819, 0xD6990624, 0xF40E3585, 0x106AA070,
        0x19A4C116, 0x1E376C08, 0x2748774C, 0x34B0BCB5, 0x391C0CB3, 0x4ED8AA4A, 0x5B9CCA4F, 0x682E6FF3, 0x748F82EE, 0x78A5636F, 0x84C87814, 0x8CC70208, 0x90BEFFFA, 0xA4506CEB, 0xBEF9A3F7, 0xC67178F2
    ];
    private const uint Sha256Adjustment = 0xC9DC06A7;
    private const uint Sigma0Adjustment = 0x059C0B80;
    private const uint Sigma1Adjustment = 0x000B92C0;
    private static readonly (uint Coef, uint Offset)[] Cs64Coefficients =
    [
        (0xE82E91B1, 0xB32700D0), (0x44DE24C6, 0x88DFF51D), (0x3BEB65BC, 0x29514038), (0xC89C5933, 0xB328CBDF), (0x8D1EC211, 0xD405B4D5), (0x314EF5D5, 0x26E55F3C), (0xE92491B1, 0x607801C6),
        (0xF0A5B9D5, 0x82B2C1FB), (0x06064CF3, 0xFA51A3DA), (0xDA79FA60, 0x207CC464), (0xBED20560, 0x3C3C74F3), (0x89F9C9F8, 0xD2D14B61), (0x35FA38C6, 0xBB04A2C1), (0xCB49E3C6, 0xC5626167)
    ];
    private const uint Cs64Factor = 0x82893933;
    private const uint Cs64Adjustment0 = 0xF2F90B1A;
    private const uint Cs64Adjustment1 = 0x0B1A0000;

    private static uint Rol16(uint v) => (v << 16) | (v >> 16);
    private static uint Ror(uint v, int n) => (v >> n) | (v << (32 - n));
    private static uint Sigma0(uint v) => (v >> 7) ^ (v << 25) ^ (v >> 18) ^ (v << 14) ^ (v >> 3);
    private static uint Sigma1(uint v) => (v >> 17) ^ (v << 15) ^ (v >> 19) ^ (v << 13) ^ (v >> 10);

    private static uint[] Rounds(uint[] state, uint[] words, int firstRound)
    {
        uint a = state[0], b = state[1], c = state[2], d = state[3], e = state[4], f = state[5], g = state[6], h = state[7];
        for (var i = firstRound; i < 64; i++)
        {
            var k = firstRound == 14 && i == 14 ? Sha256Adjustment : RoundConstants[i];
            var t1 = unchecked(h + (Ror(e, 6) ^ Ror(e, 11) ^ Ror(e, 25)) + (g ^ (e & (f ^ g))) + k + words[i]);
            var t2 = unchecked((Ror(a, 2) ^ Ror(a, 13) ^ Ror(a, 22)) + ((a & b) | (c & (a | b))));
            h = g; g = f; f = e; e = unchecked(d + t1); d = c; c = b; b = a; a = unchecked(t1 + t2);
        }
        return [a, b, c, d, e, f, g, h];
    }

    private static void ExpandSchedule(List<uint> words, int firstWord)
    {
        for (var i = firstWord; i < 64; i++)
            words.Add(unchecked(Sigma1(words[i - 2]) + words[i - 7] + Sigma0(words[i - 15]) + words[i - 16]));
    }

    private static uint[] Sha256Init(byte[] head7)
    {
        var words = new List<uint>(new uint[14]) { (uint)(head7[0] << 16 | head7[1] << 8 | head7[2]) };
        words.Add((uint)(head7[3] << 24 | head7[4] << 16 | head7[5] << 8 | head7[6]));
        for (var index = 16; index < 30; index++)
        {
            var value = Sha256Schedule[index - 16];
            if (index - 2 >= 14) value = unchecked(value + (index == 16 ? Sigma1(words[index - 2]) ^ Sigma1Adjustment : Sigma1(words[index - 2])));
            if (index - 7 >= 14) value = unchecked(value + words[index - 7]);
            if (index - 15 >= 14) value = unchecked(value + (index == 29 ? Sigma0(words[index - 15]) ^ Sigma0Adjustment : Sigma0(words[index - 15])));
            words.Add(value);
        }
        words.Add(unchecked(Sigma1(words[28]) + words[23] + Sigma0(words[15]) + words[14] + Sha256Adjustment - RoundConstants[14]));
        ExpandSchedule(words, 31);
        var working = Rounds(Sha256State, [.. words], 14);
        var result = new uint[8];
        for (var i = 0; i < 8; i++) result[i] = unchecked(Sha256Initial[i] + working[i]);
        return result;
    }

    private static byte[] Sha256Digest(byte[] data)
    {
        var length = 57 + data.Length;
        var padLen = (((55 - length) % 64) + 64) % 64;
        var padded = new List<byte>(data.Skip(7)) { 0x80 };
        padded.AddRange(new byte[padLen]);
        var bits = (ulong)length * 8;
        for (var i = 7; i >= 0; i--) padded.Add((byte)(bits >> (i * 8)));
        var state = Sha256Init(data[..7]);
        for (var offset = 0; offset < padded.Count; offset += 64)
        {
            var words = new List<uint>(64);
            for (var i = 0; i < 16; i++)
                words.Add((uint)(padded[offset + i * 4] << 24 | padded[offset + i * 4 + 1] << 16 | padded[offset + i * 4 + 2] << 8 | padded[offset + i * 4 + 3]));
            ExpandSchedule(words, 16);
            var working = Rounds(state, [.. words], 0);
            for (var i = 0; i < 8; i++) state[i] = unchecked(state[i] + working[i]);
        }
        var output = new byte[32];
        for (var i = 0; i < 8; i++)
        {
            output[i * 4] = (byte)(state[i] >> 24); output[i * 4 + 1] = (byte)(state[i] >> 16);
            output[i * 4 + 2] = (byte)(state[i] >> 8); output[i * 4 + 3] = (byte)state[i];
        }
        return output;
    }

    private static (uint, uint) Cs64Digest(byte[] data, byte[] digest)
    {
        unchecked
        {
            var keyA = BitConverter.ToUInt32(digest, 0) | 1u;
            var keyB = BitConverter.ToUInt32(digest, 4) | 1u;
            uint[] factors = [keyA * Cs64Factor, keyB * Cs64Factor];
            var terms = new List<uint>(); var offsets = new List<uint>();
            for (var i = 0; i < Cs64Coefficients.Length; i++) { terms.Add(Cs64Coefficients[i].Coef * factors[i % 2]); offsets.Add(Cs64Coefficients[i].Offset); }
            var raw = new byte[data.Length + 1];
            Array.Copy(data, 0, raw, 1, data.Length);
            var padded = new byte[(raw.Length + 3) / 4 * 4];
            Array.Copy(raw, padded, raw.Length);
            var wordList = new List<uint>();
            for (var i = 0; i < padded.Length; i += 4) wordList.Add(BitConverter.ToUInt32(padded, i));
            if (wordList.Count % 2 == 1) wordList.Add(0);
            for (var index = 0; index < wordList.Count; index++)
            {
                var word = wordList[index];
                var term = word * (index % 2 == 0 ? keyA : keyB);
                var offset = Rol16(word) * (index % 2 == 0 ? 0xEF0569FBu : 0xC31713DBu);
                if (index == 0) { term += Cs64Adjustment0 * factors[0]; offset += Cs64Adjustment1; }
                terms.Add(term); offsets.Add(offset);
            }
            uint swapAcc = 0, swapLast = 0, state = 0, acc = 0;
            for (var index = 0; index < terms.Count; index += 2)
            {
                uint x = terms[index], y = terms[index + 1];
                var t = Rol16(offsets[index] + x);
                var q = t * 0x76F50F34u;
                swapAcc += Rol16(q) * 0xC3EFEA97u + q;
                t = Rol16(offsets[index + 1] + y);
                q = t * 0x1881CE3Cu;
                swapLast = Rol16(q) * 0x35BD1EC9u + q;
                swapAcc += swapLast;
                state = state * keyA + x;
                state = Rol16(state) * 0xCF98B111u;
                state = Rol16(state) * 0x87085B9Fu;
                state = Rol16(state) * 0x12CEB96Du;
                state = Rol16(state) * 0x257E1D83u;
                acc += state;
                t = state * keyB + y;
                t = Rol16(t) * 0xA27416F5u;
                t = Rol16(t) * 0xD38396FFu;
                state = Rol16(Rol16(t) * 0x7C932B89u) * 0xBFA49F69u;
                acc += state;
            }
            return (swapLast ^ state, swapAcc ^ acc);
        }
    }

    /// <summary>生成 Sec-MS-GEC v2 令牌。<paramref name="unixSeconds"/> 仅用于测试。</summary>
    public static string GenerateSecMsGec(double? unixSeconds = null)
    {
        var ticks = unixSeconds ?? (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + _clockSkewSeconds);
        ticks += 11644473600d;
        ticks -= ticks % 300;
        ticks *= 1e9 / 100;
        var data = Encoding.ASCII.GetBytes(ticks.ToString("F0", CultureInfo.InvariantCulture) + TrustedClientToken);
        var digest = Sha256Digest(data);
        var (a, b) = Cs64Digest(data, digest);
        var cs = new byte[8];
        BitConverter.GetBytes(a).CopyTo(cs, 0); BitConverter.GetBytes(b).CopyTo(cs, 4);
        return Convert.ToHexString(cs) + "-" + Convert.ToHexString(digest);
    }

    // ───────────────────────── 合成 ─────────────────────────

    private static string TimestampText() =>
        DateTime.UtcNow.ToString("ddd MMM dd yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " GMT+0000 (Coordinated Universal Time)";

    /// <summary>去掉 XML 不允许的控制字符并转义，防止 SSML 注入或被服务端拒绝。</summary>
    internal static string EscapeText(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (var ch in text)
        {
            if (ch < 0x20 && ch is not ('\t' or '\n' or '\r')) { sb.Append(' '); continue; }
            sb.Append(ch switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", '\'' => "&apos;", _ => ch.ToString() });
        }
        return sb.ToString();
    }

    internal static string SafeVoice(string? voice)
    {
        var v = (voice ?? "").Trim();
        return v.Length > 0 && v.Length <= 80 && v.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_') ? v : DefaultVoice;
    }

    /// <summary>语速：-10..10 档映射成 -50%..+50%。</summary>
    public static string RateText(int level)
    {
        var pct = Math.Clamp(level, -10, 10) * 5;
        return (pct >= 0 ? "+" : "") + pct + "%";
    }

    internal static string BuildSsml(string text, string voice, int rateLevel) =>
        "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='zh-CN'>" +
        $"<voice name='{SafeVoice(voice)}'><prosody pitch='+0Hz' rate='{RateText(rateLevel)}' volume='+0%'>{EscapeText(text)}</prosody></voice></speak>";

    /// <summary>合成一段文字，返回 MP3（24kHz / 48kbps / 单声道）。失败时抛出带原因的异常。</summary>
    public static async Task<byte[]> SynthesizeAsync(string text, string voice, int rateLevel, CancellationToken token, int timeoutSeconds = 15)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("没有可朗读的文字");
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            using var ws = new ClientWebSocket();
            try { return await SynthesizeOnceAsync(ws, text, voice, rateLevel, timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("Edge 语音服务响应超时（请检查网络）"); }
            catch (WebSocketException) when (attempt == 0 && FixClockSkew(ws)) { /* 本机时钟与服务器不同步导致令牌失效：校正后重试一次 */ }
            catch (WebSocketException ex) { throw new InvalidOperationException($"连接 Edge 语音服务失败：{ex.Message}", ex); }
        }
    }

    /// <summary>被拒绝（403）时，用服务器返回的 Date 头校正令牌所用的时钟。</summary>
    private static bool FixClockSkew(ClientWebSocket ws)
    {
        try
        {
            if (ws.HttpResponseHeaders is { } headers
                && headers.FirstOrDefault(x => x.Key.Equals("Date", StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault() is { } date
                && DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var server))
            {
                var skew = server.ToUnixTimeMilliseconds() / 1000.0 - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                if (Math.Abs(skew) < 1) return false;   // 时钟没问题，不是令牌问题
                _clockSkewSeconds = skew;
                return true;
            }
        }
        catch { /* ignored */ }
        return false;
    }

    private static async Task<byte[]> SynthesizeOnceAsync(ClientWebSocket ws, string text, string voice, int rateLevel, CancellationToken token)
    {
        ws.Options.CollectHttpResponseDetails = true;
        ws.Options.SetRequestHeader("Pragma", "no-cache");
        ws.Options.SetRequestHeader("Cache-Control", "no-cache");
        ws.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
        ws.Options.SetRequestHeader("User-Agent", $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{ChromiumMajor}.0.0.0 Safari/537.36 Edg/{ChromiumMajor}.0.0.0");
        ws.Options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
        ws.Options.SetRequestHeader("Cookie", "muid=" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + ";");
        var uri = new Uri($"wss://{Host}/edge/v1?TrustedClientToken={TrustedClientToken}&ConnectionId={Guid.NewGuid():N}" +
                          $"&Sec-MS-GEC={GenerateSecMsGec()}&Sec-MS-GEC-Version=2-{ChromiumFullVersion}");
        await ws.ConnectAsync(uri, token);

        var config = $"X-Timestamp:{TimestampText()}\r\nContent-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n" +
                     "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"false\"},\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}\r\n";
        await ws.SendAsync(Encoding.UTF8.GetBytes(config), WebSocketMessageType.Text, true, token);
        var ssml = $"X-RequestId:{Guid.NewGuid():N}\r\nContent-Type:application/ssml+xml\r\nX-Timestamp:{TimestampText()}Z\r\nPath:ssml\r\n\r\n{BuildSsml(text, voice, rateLevel)}";
        await ws.SendAsync(Encoding.UTF8.GetBytes(ssml), WebSocketMessageType.Text, true, token);

        using var audio = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var finished = false;
        while (!finished && ws.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, token);
                if (result.MessageType == WebSocketMessageType.Close) goto done;
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var bytes = message.ToArray();
            if (result.MessageType == WebSocketMessageType.Text)
            {
                if (Encoding.UTF8.GetString(bytes).Contains("Path:turn.end", StringComparison.Ordinal)) finished = true;
            }
            else if (bytes.Length >= 2)
            {
                var headerLength = bytes[0] << 8 | bytes[1];
                if (headerLength + 2 > bytes.Length) continue;
                var headers = Encoding.ASCII.GetString(bytes, 2, headerLength);
                if (headers.Contains("Path:audio", StringComparison.Ordinal) && bytes.Length > headerLength + 2)
                    audio.Write(bytes, headerLength + 2, bytes.Length - headerLength - 2);
            }
        }
        done:
        try { if (ws.State == WebSocketState.Open) await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { /* ignored */ }
        if (audio.Length == 0) throw new InvalidOperationException("Edge 语音服务没有返回音频（声线名称可能无效，或服务暂不可用）");
        return audio.ToArray();
    }
}
