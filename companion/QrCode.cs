using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;

namespace MobKeyCompanion
{
    /// <summary>
    /// Pure C# ISO/IEC 18004 QR Code encoder (Byte mode, Error Correction Level M, Versions 1..10).
    /// Zero external dependencies.
    /// </summary>
    public static class QrCode
    {
        private struct VersionSpec
        {
            public int TotalCodewords;
            public int EcPerBlock;
            public int G1Blocks;
            public int G1Data;
            public int G2Blocks;
            public int G2Data;
            public int RemainderBits;
            public int[] AlignCoords;
        }

        // ISO 18004 EC Level M specifications for Versions 1..10
        private static readonly VersionSpec[] Specs = new[]
        {
            new VersionSpec { TotalCodewords = 26,  EcPerBlock = 10, G1Blocks = 1, G1Data = 16, G2Blocks = 0, G2Data = 0,  RemainderBits = 0, AlignCoords = new int[0] },
            new VersionSpec { TotalCodewords = 44,  EcPerBlock = 16, G1Blocks = 1, G1Data = 28, G2Blocks = 0, G2Data = 0,  RemainderBits = 7, AlignCoords = new[] { 6, 18 } },
            new VersionSpec { TotalCodewords = 70,  EcPerBlock = 26, G1Blocks = 1, G1Data = 44, G2Blocks = 0, G2Data = 0,  RemainderBits = 7, AlignCoords = new[] { 6, 22 } },
            new VersionSpec { TotalCodewords = 100, EcPerBlock = 18, G1Blocks = 2, G1Data = 32, G2Blocks = 0, G2Data = 0,  RemainderBits = 7, AlignCoords = new[] { 6, 26 } },
            new VersionSpec { TotalCodewords = 134, EcPerBlock = 24, G1Blocks = 2, G1Data = 43, G2Blocks = 0, G2Data = 0,  RemainderBits = 7, AlignCoords = new[] { 6, 30 } },
            new VersionSpec { TotalCodewords = 172, EcPerBlock = 16, G1Blocks = 4, G1Data = 27, G2Blocks = 0, G2Data = 0,  RemainderBits = 7, AlignCoords = new[] { 6, 34 } },
            new VersionSpec { TotalCodewords = 196, EcPerBlock = 18, G1Blocks = 4, G1Data = 31, G2Blocks = 0, G2Data = 0,  RemainderBits = 0, AlignCoords = new[] { 6, 22, 38 } },
            new VersionSpec { TotalCodewords = 242, EcPerBlock = 22, G1Blocks = 2, G1Data = 38, G2Blocks = 2, G2Data = 39, RemainderBits = 0, AlignCoords = new[] { 6, 24, 42 } },
            new VersionSpec { TotalCodewords = 292, EcPerBlock = 22, G1Blocks = 3, G1Data = 36, G2Blocks = 2, G2Data = 37, RemainderBits = 0, AlignCoords = new[] { 6, 26, 46 } },
            new VersionSpec { TotalCodewords = 346, EcPerBlock = 26, G1Blocks = 4, G1Data = 43, G2Blocks = 1, G2Data = 44, RemainderBits = 0, AlignCoords = new[] { 6, 28, 50 } },
        };

        private static readonly byte[] GfExp = new byte[512];
        private static readonly byte[] GfLog = new byte[256];

        static QrCode()
        {
            int x = 1;
            for (int i = 0; i < 255; i++)
            {
                GfExp[i] = (byte)x;
                GfLog[x] = (byte)i;
                x <<= 1;
                if ((x & 0x100) != 0) x ^= 0x11D;
            }
            for (int i = 255; i < 512; i++)
            {
                GfExp[i] = GfExp[i - 255];
            }
        }

        public static Bitmap RenderBitmap(string text, int pixelSize = 240)
        {
            bool[,] modules = Encode(text);
            int n = modules.GetLength(0);
            int quiet = 4;
            int total = n + quiet * 2;
            int scale = Math.Max(2, pixelSize / total);
            int imgSize = total * scale;

            var bmp = new Bitmap(imgSize, imgSize);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                using (var black = new SolidBrush(Color.FromArgb(15, 23, 42)))
                {
                    for (int r = 0; r < n; r++)
                    {
                        for (int c = 0; c < n; c++)
                        {
                            if (modules[r, c])
                            {
                                g.FillRectangle(black, (c + quiet) * scale, (r + quiet) * scale, scale, scale);
                            }
                        }
                    }
                }
            }
            return bmp;
        }

        public static bool[,] Encode(string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text ?? string.Empty);
            int version = -1;
            for (int v = 1; v <= 10; v++)
            {
                VersionSpec sp = Specs[v - 1];
                int dataBytes = sp.G1Blocks * sp.G1Data + sp.G2Blocks * sp.G2Data;
                int headerBits = 4 + (v <= 9 ? 8 : 16);
                int maxPayloadBytes = (dataBytes * 8 - headerBits) / 8;
                if (payload.Length <= maxPayloadBytes)
                {
                    version = v;
                    break;
                }
            }
            if (version < 0) throw new ArgumentException("QR payload too long for Versions 1..10.");

            VersionSpec spec = Specs[version - 1];
            int totalDataCodewords = spec.G1Blocks * spec.G1Data + spec.G2Blocks * spec.G2Data;

            var bits = new List<int>(totalDataCodewords * 8);
            AppendBits(bits, 0x4, 4); // Byte mode
            AppendBits(bits, payload.Length, version <= 9 ? 8 : 16);
            foreach (byte b in payload) AppendBits(bits, b, 8);

            int maxBits = totalDataCodewords * 8;
            int terminator = Math.Min(4, maxBits - bits.Count);
            AppendBits(bits, 0, terminator);
            while (bits.Count % 8 != 0) bits.Add(0);

            byte[] dataCodewords = new byte[totalDataCodewords];
            for (int i = 0; i < bits.Count / 8; i++)
            {
                int val = 0;
                for (int b = 0; b < 8; b++) val = (val << 1) | bits[i * 8 + b];
                dataCodewords[i] = (byte)val;
            }
            bool padAlt = true;
            for (int i = bits.Count / 8; i < totalDataCodewords; i++)
            {
                dataCodewords[i] = padAlt ? (byte)0xEC : (byte)0x11;
                padAlt = !padAlt;
            }

            // Split into blocks and compute Reed-Solomon EC codewords
            int totalBlocks = spec.G1Blocks + spec.G2Blocks;
            byte[][] dataBlocks = new byte[totalBlocks][];
            byte[][] ecBlocks = new byte[totalBlocks][];
            byte[] gen = BuildRsGenerator(spec.EcPerBlock);

            int offset = 0;
            for (int b = 0; b < totalBlocks; b++)
            {
                int len = b < spec.G1Blocks ? spec.G1Data : spec.G2Data;
                dataBlocks[b] = new byte[len];
                Array.Copy(dataCodewords, offset, dataBlocks[b], 0, len);
                offset += len;
                ecBlocks[b] = ComputeRsRemainder(dataBlocks[b], gen, spec.EcPerBlock);
            }

            // Interleave codewords
            var finalBits = new List<int>(spec.TotalCodewords * 8 + spec.RemainderBits);
            int maxDataLen = Math.Max(spec.G1Data, spec.G2Data);
            for (int i = 0; i < maxDataLen; i++)
            {
                for (int b = 0; b < totalBlocks; b++)
                {
                    if (i < dataBlocks[b].Length) AppendBits(finalBits, dataBlocks[b][i], 8);
                }
            }
            for (int i = 0; i < spec.EcPerBlock; i++)
            {
                for (int b = 0; b < totalBlocks; b++)
                {
                    AppendBits(finalBits, ecBlocks[b][i], 8);
                }
            }
            for (int i = 0; i < spec.RemainderBits; i++) finalBits.Add(0);

            int size = version * 4 + 17;
            bool[,] isFunc = new bool[size, size];
            bool[,] baseGrid = BuildFunctionPatterns(version, size, isFunc, spec.AlignCoords);
            PlaceDataBits(baseGrid, isFunc, size, finalBits);

            int bestMask = 0;
            int bestPenalty = int.MaxValue;
            bool[,] bestGrid = null;

            for (int mask = 0; mask < 8; mask++)
            {
                bool[,] cand = (bool[,])baseGrid.Clone();
                ApplyMask(cand, isFunc, size, mask);
                DrawFormatBits(cand, size, mask); // EC level M
                if (version >= 7) DrawVersionBits(cand, size, version);
                int penalty = ComputePenalty(cand, size);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                    bestGrid = cand;
                }
            }

            return bestGrid;
        }

        private static bool[,] BuildFunctionPatterns(int version, int size, bool[,] isFunc, int[] alignCoords)
        {
            bool[,] grid = new bool[size, size];
            Action<int, int, bool> setFunc = (r, c, val) =>
            {
                if (r >= 0 && r < size && c >= 0 && c < size)
                {
                    grid[r, c] = val;
                    isFunc[r, c] = true;
                }
            };

            // Finder patterns + separators
            Action<int, int> drawFinder = (top, left) =>
            {
                for (int r = -1; r <= 7; r++)
                {
                    for (int c = -1; c <= 7; c++)
                    {
                        bool dark = (r >= 0 && r <= 6 && c >= 0 && c <= 6) &&
                                    (r == 0 || r == 6 || c == 0 || c == 6 || (r >= 2 && r <= 4 && c >= 2 && c <= 4));
                        setFunc(top + r, left + c, dark);
                    }
                }
            };
            drawFinder(0, 0);
            drawFinder(0, size - 7);
            drawFinder(size - 7, 0);

            // Alignment patterns
            for (int i = 0; i < alignCoords.Length; i++)
            {
                for (int j = 0; j < alignCoords.Length; j++)
                {
                    if ((i == 0 && j == 0) ||
                        (i == 0 && j == alignCoords.Length - 1) ||
                        (i == alignCoords.Length - 1 && j == 0)) continue;

                    int cr = alignCoords[i];
                    int cc = alignCoords[j];
                    for (int dr = -2; dr <= 2; dr++)
                    {
                        for (int dc = -2; dc <= 2; dc++)
                        {
                            bool dark = Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1;
                            setFunc(cr + dr, cc + dc, dark);
                        }
                    }
                }
            }

            // Timing patterns
            for (int i = 8; i < size - 8; i++)
            {
                bool dark = (i % 2 == 0);
                if (!isFunc[6, i]) setFunc(6, i, dark);
                if (!isFunc[i, 6]) setFunc(i, 6, dark);
            }

            // Dark module
            setFunc(size - 8, 8, true);

            // Reserve format info cells
            for (int i = 0; i <= 8; i++)
            {
                if (!isFunc[8, i]) isFunc[8, i] = true;
                if (!isFunc[i, 8]) isFunc[i, 8] = true;
            }
            for (int i = size - 8; i < size; i++)
            {
                isFunc[8, i] = true;
                isFunc[i, 8] = true;
            }

            // Reserve version info cells (V7+)
            if (version >= 7)
            {
                for (int i = 0; i < 6; i++)
                {
                    for (int j = 0; j < 3; j++)
                    {
                        isFunc[i, size - 11 + j] = true;
                        isFunc[size - 11 + j, i] = true;
                    }
                }
            }

            return grid;
        }

        private static void PlaceDataBits(bool[,] grid, bool[,] isFunc, int size, List<int> bits)
        {
            int idx = 0;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < size; vert++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int c = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int r = upward ? size - 1 - vert : vert;
                        if (!isFunc[r, c] && idx < bits.Count)
                        {
                            grid[r, c] = bits[idx++] != 0;
                        }
                    }
                }
            }
        }

        private static void ApplyMask(bool[,] grid, bool[,] isFunc, int size, int mask)
        {
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    if (isFunc[r, c]) continue;
                    bool inv;
                    switch (mask)
                    {
                        case 0: inv = (r + c) % 2 == 0; break;
                        case 1: inv = r % 2 == 0; break;
                        case 2: inv = c % 3 == 0; break;
                        case 3: inv = (r + c) % 3 == 0; break;
                        case 4: inv = (r / 2 + c / 3) % 2 == 0; break;
                        case 5: inv = (r * c) % 2 + (r * c) % 3 == 0; break;
                        case 6: inv = ((r * c) % 2 + (r * c) % 3) % 2 == 0; break;
                        default: inv = ((r + c) % 2 + (r * c) % 3) % 2 == 0; break;
                    }
                    if (inv) grid[r, c] = !grid[r, c];
                }
            }
        }

        private static void DrawFormatBits(bool[,] grid, int size, int mask)
        {
            // EC Level M = 00
            int data = (0 << 3) | mask;
            int rem = data;
            for (int i = 0; i < 10; i++) rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
            int bits = ((data << 10) | rem) ^ 0x5412;

            for (int i = 0; i <= 5; i++) grid[8, i] = ((bits >> (14 - i)) & 1) != 0;
            grid[8, 7] = ((bits >> 8) & 1) != 0;
            grid[8, 8] = ((bits >> 7) & 1) != 0;
            grid[7, 8] = ((bits >> 6) & 1) != 0;
            for (int i = 9; i < 15; i++) grid[14 - i, 8] = ((bits >> (14 - i)) & 1) != 0;

            for (int i = 0; i < 7; i++) grid[size - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
            for (int i = 7; i < 15; i++) grid[8, size - 15 + i] = ((bits >> (14 - i)) & 1) != 0;
            grid[size - 8, 8] = true;
        }

        private static void DrawVersionBits(bool[,] grid, int size, int version)
        {
            int rem = version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
            int bits = (version << 12) | rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((bits >> i) & 1) != 0;
                int a = size - 11 + i % 3;
                int b = i / 3;
                grid[b, a] = bit;
                grid[a, b] = bit;
            }
        }

        private static int ComputePenalty(bool[,] grid, int size)
        {
            int penalty = 0;
            // Rule 1: 5+ consecutive same-color modules
            for (int r = 0; r < size; r++)
            {
                int run = 1;
                for (int c = 1; c < size; c++)
                {
                    if (grid[r, c] == grid[r, c - 1])
                    {
                        run++;
                        if (run == 5) penalty += 3;
                        else if (run > 5) penalty++;
                    }
                    else run = 1;
                }
            }
            for (int c = 0; c < size; c++)
            {
                int run = 1;
                for (int r = 1; r < size; r++)
                {
                    if (grid[r, c] == grid[r - 1, c])
                    {
                        run++;
                        if (run == 5) penalty += 3;
                        else if (run > 5) penalty++;
                    }
                    else run = 1;
                }
            }

            // Rule 2: 2x2 blocks
            for (int r = 0; r < size - 1; r++)
            {
                for (int c = 0; c < size - 1; c++)
                {
                    bool v = grid[r, c];
                    if (v == grid[r, c + 1] && v == grid[r + 1, c] && v == grid[r + 1, c + 1]) penalty += 3;
                }
            }

            // Rule 3: 1:1:3:1:1 pattern (Simplified fast scan)
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c <= size - 11; c++)
                {
                    if (MatchesFinderLike(grid, r, c, 0, 1) || MatchesFinderLike(grid, r, c, 0, 1, true)) penalty += 40;
                }
            }
            for (int c = 0; c < size; c++)
            {
                for (int r = 0; r <= size - 11; r++)
                {
                    if (MatchesFinderLike(grid, r, c, 1, 0) || MatchesFinderLike(grid, r, c, 1, 0, true)) penalty += 40;
                }
            }

            // Rule 4: Balance of dark modules
            int dark = 0;
            for (int r = 0; r < size; r++)
                for (int c = 0; c < size; c++)
                    if (grid[r, c]) dark++;
            int total = size * size;
            int k = Math.Abs(dark * 20 - total * 10) / total;
            penalty += k * 10;

            return penalty;
        }

        private static bool MatchesFinderLike(bool[,] g, int r, int c, int dr, int dc, bool reverse = false)
        {
            // Pattern: 0000 1 0 111 0 1 (or reversed)
            int[] pat = reverse
                ? new[] { 1, 0, 1, 1, 1, 0, 1, 0, 0, 0, 0 }
                : new[] { 0, 0, 0, 0, 1, 0, 1, 1, 1, 0, 1 };
            for (int i = 0; i < 11; i++)
            {
                if ((g[r + i * dr, c + i * dc] ? 1 : 0) != pat[i]) return false;
            }
            return true;
        }

        private static void AppendBits(List<int> list, int val, int count)
        {
            for (int i = count - 1; i >= 0; i--) list.Add((val >> i) & 1);
        }

        private static byte GfMul(byte a, byte b)
        {
            if (a == 0 || b == 0) return 0;
            return GfExp[GfLog[a] + GfLog[b]];
        }

        private static byte[] BuildRsGenerator(int degree)
        {
            byte[] res = new byte[degree];
            res[degree - 1] = 1;
            byte root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    res[j] = GfMul(res[j], root);
                    if (j + 1 < degree) res[j] ^= res[j + 1];
                }
                root = GfMul(root, 2);
            }
            return res;
        }

        private static byte[] ComputeRsRemainder(byte[] data, byte[] gen, int degree)
        {
            byte[] rem = new byte[degree];
            foreach (byte b in data)
            {
                byte factor = (byte)(b ^ rem[0]);
                Array.Copy(rem, 1, rem, 0, degree - 1);
                rem[degree - 1] = 0;
                for (int i = 0; i < degree; i++)
                {
                    rem[i] ^= GfMul(gen[i], factor);
                }
            }
            return rem;
        }
    }
}
