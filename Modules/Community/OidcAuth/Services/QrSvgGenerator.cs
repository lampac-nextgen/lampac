using System;
using System.Collections.Generic;
using System.Text;

namespace OidcAuth.Services
{
    internal static class QrSvgGenerator
    {
        readonly struct VersionInfo
        {
            public readonly int TotalCodewords;
            public readonly int EcPerBlock;
            public readonly int G1Blocks;
            public readonly int G1Data;
            public readonly int G2Blocks;
            public readonly int G2Data;
            public readonly int[] Alignment;

            public VersionInfo(int total, int ec, int g1b, int g1d, int g2b, int g2d, int[] alignment)
            {
                TotalCodewords = total;
                EcPerBlock = ec;
                G1Blocks = g1b;
                G1Data = g1d;
                G2Blocks = g2b;
                G2Data = g2d;
                Alignment = alignment;
            }

            public int DataCodewords => G1Blocks * G1Data + G2Blocks * G2Data;
        }

        static readonly VersionInfo[] Versions =
        {
            default,
            new(26,  10, 1, 16, 0, 0,  Array.Empty<int>()),
            new(44,  16, 1, 28, 0, 0,  new[] { 6, 18 }),
            new(70,  26, 1, 44, 0, 0,  new[] { 6, 22 }),
            new(100, 18, 2, 32, 0, 0,  new[] { 6, 26 }),
            new(134, 24, 2, 43, 0, 0,  new[] { 6, 30 }),
            new(172, 16, 4, 27, 0, 0,  new[] { 6, 34 }),
            new(196, 18, 4, 31, 0, 0,  new[] { 6, 22, 38 }),
            new(242, 22, 2, 38, 2, 39, new[] { 6, 24, 42 }),
            new(292, 22, 3, 36, 2, 37, new[] { 6, 26, 46 }),
            new(346, 26, 4, 43, 1, 44, new[] { 6, 28, 50 }),
            new(404, 30, 1, 50, 4, 51, new[] { 6, 30, 54 }),
            new(466, 22, 6, 36, 2, 37, new[] { 6, 32, 58 }),
            new(532, 22, 8, 37, 1, 38, new[] { 6, 34, 62 }),
            new(581, 24, 4, 40, 5, 41, new[] { 6, 26, 46, 66 })
        };

        public static string RenderSvg(string text, int quietZone = 4)
        {
            bool[,] matrix = Encode(text);
            int size = matrix.GetLength(0);
            int dim = size + quietZone * 2;

            var sb = new StringBuilder(size * size * 2);
            sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 ");
            sb.Append(dim).Append(' ').Append(dim);
            sb.Append("\" shape-rendering=\"crispEdges\"><rect width=\"100%\" height=\"100%\" fill=\"#ffffff\"/><path fill=\"#000000\" d=\"");

            for (int y = 0; y < size; y++)
            {
                int x = 0;
                while (x < size)
                {
                    if (!matrix[y, x])
                    {
                        x++;
                        continue;
                    }

                    int run = 1;
                    while (x + run < size && matrix[y, x + run])
                        run++;

                    sb.Append('M').Append(x + quietZone).Append(',').Append(y + quietZone)
                      .Append('h').Append(run).Append("v1h-").Append(run).Append('z');
                    x += run;
                }
            }

            sb.Append("\"/></svg>");
            return sb.ToString();
        }

        public static bool[,] Encode(string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text ?? "");
            int version = SelectVersion(payload.Length);
            VersionInfo info = Versions[version];

            byte[] dataCodewords = BuildDataCodewords(payload, version, info.DataCodewords);
            byte[] allCodewords = InterleaveWithEc(dataCodewords, info);

            int size = 17 + version * 4;
            bool[,] baseModules = new bool[size, size];
            bool[,] isFunction = new bool[size, size];

            DrawFunctionPatterns(baseModules, isFunction, version, info.Alignment);
            PlaceDataBits(baseModules, isFunction, allCodewords);

            int bestMask = 0;
            int bestPenalty = int.MaxValue;
            bool[,] bestMatrix = baseModules;

            for (int mask = 0; mask < 8; mask++)
            {
                bool[,] candidate = ApplyMask(baseModules, isFunction, mask);
                DrawFormatBits(candidate, mask);
                int penalty = ComputePenalty(candidate);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                    bestMatrix = candidate;
                }
            }

            _ = bestMask;
            return bestMatrix;
        }

        static int SelectVersion(int byteCount)
        {
            for (int v = 1; v < Versions.Length; v++)
            {
                int countBits = v <= 9 ? 8 : 16;
                int capacityBits = Versions[v].DataCodewords * 8;
                if (4 + countBits + byteCount * 8 <= capacityBits)
                    return v;
            }

            throw new InvalidOperationException("QR payload is too long");
        }

        static byte[] BuildDataCodewords(byte[] payload, int version, int dataCodewords)
        {
            var bits = new List<bool>(dataCodewords * 8);
            AppendBits(bits, 0b0100, 4);
            AppendBits(bits, payload.Length, version <= 9 ? 8 : 16);
            foreach (byte b in payload)
                AppendBits(bits, b, 8);

            int maxBits = dataCodewords * 8;
            int terminator = Math.Min(4, maxBits - bits.Count);
            AppendBits(bits, 0, terminator);

            while (bits.Count % 8 != 0)
                bits.Add(false);

            byte[] result = new byte[dataCodewords];
            int idx = 0;
            for (int i = 0; i < bits.Count; i += 8)
            {
                int val = 0;
                for (int j = 0; j < 8; j++)
                    val = (val << 1) | (bits[i + j] ? 1 : 0);
                result[idx++] = (byte)val;
            }

            byte[] pad = { 0xEC, 0x11 };
            int p = 0;
            while (idx < dataCodewords)
                result[idx++] = pad[p++ & 1];

            return result;
        }

        static void AppendBits(List<bool> bits, int value, int length)
        {
            for (int i = length - 1; i >= 0; i--)
                bits.Add(((value >> i) & 1) != 0);
        }

        static byte[] InterleaveWithEc(byte[] data, VersionInfo info)
        {
            int numBlocks = info.G1Blocks + info.G2Blocks;
            var dataBlocks = new byte[numBlocks][];
            var ecBlocks = new byte[numBlocks][];
            byte[] gen = ReedSolomonGenerator(info.EcPerBlock);

            int offset = 0;
            for (int i = 0; i < numBlocks; i++)
            {
                int len = i < info.G1Blocks ? info.G1Data : info.G2Data;
                byte[] block = new byte[len];
                Buffer.BlockCopy(data, offset, block, 0, len);
                offset += len;

                dataBlocks[i] = block;
                ecBlocks[i] = ReedSolomonRemainder(block, gen);
            }

            byte[] output = new byte[info.TotalCodewords];
            int pos = 0;
            int maxDataLen = Math.Max(info.G1Data, info.G2Data);

            for (int col = 0; col < maxDataLen; col++)
            {
                for (int b = 0; b < numBlocks; b++)
                {
                    if (col < dataBlocks[b].Length)
                        output[pos++] = dataBlocks[b][col];
                }
            }

            for (int col = 0; col < info.EcPerBlock; col++)
            {
                for (int b = 0; b < numBlocks; b++)
                    output[pos++] = ecBlocks[b][col];
            }

            return output;
        }

        static byte[] ReedSolomonGenerator(int degree)
        {
            byte[] poly = new byte[degree];
            poly[degree - 1] = 1;
            byte root = 1;

            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    poly[j] = GfMul(poly[j], root);
                    if (j + 1 < degree)
                        poly[j] ^= poly[j + 1];
                }
                root = GfMul(root, 2);
            }

            return poly;
        }

        static byte[] ReedSolomonRemainder(byte[] data, byte[] gen)
        {
            int ecLen = gen.Length;
            byte[] rem = new byte[ecLen];

            foreach (byte b in data)
            {
                byte factor = (byte)(b ^ rem[0]);
                Buffer.BlockCopy(rem, 1, rem, 0, ecLen - 1);
                rem[ecLen - 1] = 0;
                for (int i = 0; i < ecLen; i++)
                    rem[i] ^= GfMul(gen[i], factor);
            }

            return rem;
        }

        static byte GfMul(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int version, int[] alignment)
        {
            int size = modules.GetLength(0);

            for (int i = 0; i < size; i++)
            {
                SetFunction(modules, isFunction, 6, i, i % 2 == 0);
                SetFunction(modules, isFunction, i, 6, i % 2 == 0);
            }

            DrawFinder(modules, isFunction, 3, 3);
            DrawFinder(modules, isFunction, size - 4, 3);
            DrawFinder(modules, isFunction, 3, size - 4);

            int n = alignment.Length;
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++)
                {
                    if ((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0))
                        continue;
                    DrawAlignment(modules, isFunction, alignment[i], alignment[j]);
                }
            }

            DrawFormatPlaceholder(modules, isFunction);
            SetFunction(modules, isFunction, size - 8, 8, true);

            if (version >= 7)
                DrawVersionBits(modules, isFunction, version);
        }

        static void DrawFinder(bool[,] modules, bool[,] isFunction, int cx, int cy)
        {
            int size = modules.GetLength(0);
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx;
                    int y = cy + dy;
                    if (x < 0 || y < 0 || x >= size || y >= size)
                        continue;

                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    bool dark = dist != 2 && dist != 4;
                    SetFunction(modules, isFunction, y, x, dark);
                }
            }
        }

        static void DrawAlignment(bool[,] modules, bool[,] isFunction, int cx, int cy)
        {
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunction(modules, isFunction, cy + dy, cx + dx, dist != 1);
                }
            }
        }

        static void DrawFormatPlaceholder(bool[,] modules, bool[,] isFunction)
        {
            int size = modules.GetLength(0);
            for (int i = 0; i <= 8; i++)
            {
                if (i != 6)
                {
                    SetFunction(modules, isFunction, 8, i, false);
                    SetFunction(modules, isFunction, i, 8, false);
                }
            }

            for (int i = 0; i < 8; i++)
                SetFunction(modules, isFunction, 8, size - 1 - i, false);

            for (int i = 0; i < 7; i++)
                SetFunction(modules, isFunction, size - 1 - i, 8, false);
        }

        static void DrawFormatBits(bool[,] modules, int mask)
        {
            int size = modules.GetLength(0);
            // EC Level M = 00
            int data = (0b00 << 3) | mask;
            int rem = data;
            for (int i = 0; i < 10; i++)
                rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = ((data << 10) | rem) ^ 0x5412;

            for (int i = 0; i <= 5; i++)
                modules[i, 8] = ((bits >> i) & 1) != 0;
            modules[7, 8] = ((bits >> 6) & 1) != 0;
            modules[8, 8] = ((bits >> 7) & 1) != 0;
            modules[8, 7] = ((bits >> 8) & 1) != 0;
            for (int i = 9; i < 15; i++)
                modules[8, 14 - i] = ((bits >> i) & 1) != 0;

            for (int i = 0; i < 8; i++)
                modules[8, size - 1 - i] = ((bits >> i) & 1) != 0;
            for (int i = 8; i < 15; i++)
                modules[size - 15 + i, 8] = ((bits >> i) & 1) != 0;
            modules[size - 8, 8] = true;
        }

        static void DrawVersionBits(bool[,] modules, bool[,] isFunction, int version)
        {
            int size = modules.GetLength(0);
            int rem = version;
            for (int i = 0; i < 12; i++)
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int bits = (version << 12) | rem;

            for (int i = 0; i < 18; i++)
            {
                bool bit = ((bits >> i) & 1) != 0;
                int a = size - 11 + (i % 3);
                int b = i / 3;
                SetFunction(modules, isFunction, a, b, bit);
                SetFunction(modules, isFunction, b, a, bit);
            }
        }

        static void SetFunction(bool[,] modules, bool[,] isFunction, int row, int col, bool dark)
        {
            modules[row, col] = dark;
            isFunction[row, col] = true;
        }

        static void PlaceDataBits(bool[,] modules, bool[,] isFunction, byte[] codewords)
        {
            int size = modules.GetLength(0);
            int bitIndex = 0;
            int totalBits = codewords.Length * 8;

            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6)
                    right = 5;

                for (int vert = 0; vert < size; vert++)
                {
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;

                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        if (isFunction[y, x])
                            continue;

                        bool dark = false;
                        if (bitIndex < totalBits)
                            dark = ((codewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                        bitIndex++;

                        modules[y, x] = dark;
                    }
                }
            }
        }

        static bool[,] ApplyMask(bool[,] baseModules, bool[,] isFunction, int mask)
        {
            int size = baseModules.GetLength(0);
            bool[,] result = new bool[size, size];

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool invert = !isFunction[y, x] && mask switch
                    {
                        0 => (x + y) % 2 == 0,
                        1 => y % 2 == 0,
                        2 => x % 3 == 0,
                        3 => (x + y) % 3 == 0,
                        4 => (y / 2 + x / 3) % 2 == 0,
                        5 => (x * y) % 2 + (x * y) % 3 == 0,
                        6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                        7 => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
                        _ => false
                    };

                    result[y, x] = baseModules[y, x] ^ invert;
                }
            }

            return result;
        }

        static int ComputePenalty(bool[,] m)
        {
            int size = m.GetLength(0);
            int penalty = 0;

            for (int y = 0; y < size; y++)
            {
                int runLen = 1;
                for (int x = 1; x < size; x++)
                {
                    if (m[y, x] == m[y, x - 1])
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty += 1;
                    }
                    else
                    {
                        runLen = 1;
                    }
                }
            }

            for (int x = 0; x < size; x++)
            {
                int runLen = 1;
                for (int y = 1; y < size; y++)
                {
                    if (m[y, x] == m[y - 1, x])
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty += 1;
                    }
                    else
                    {
                        runLen = 1;
                    }
                }
            }

            for (int y = 0; y < size - 1; y++)
            {
                for (int x = 0; x < size - 1; x++)
                {
                    bool c = m[y, x];
                    if (c == m[y, x + 1] && c == m[y + 1, x] && c == m[y + 1, x + 1])
                        penalty += 3;
                }
            }

            int dark = 0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    if (m[y, x]) dark++;

            int total = size * size;
            int k = Math.Abs(dark * 20 - total * 10) / total;
            penalty += k * 10;

            return penalty;
        }
    }
}
