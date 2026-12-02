using Avalonia;
using Avalonia.Media.Imaging;
using FFmpeg.AutoGen;
using System;
using System.Collections.Generic;

namespace FaceShield.Services.Video
{
    // ✅ 마스크(알파>0) 영역에만 블러를 적용해 "프리뷰"용 비트맵을 생성
    public static class PreviewBlurProcessor
    {
        [ThreadStatic]
        private static MaskedVideoExporter? _previewExporter;
        [ThreadStatic]
        private static int _previewExporterGeneration;
        private static int _rendererGeneration;

        internal static void ReleaseCachedRenderer()
        {
            int generation = System.Threading.Interlocked.Increment(ref _rendererGeneration);
            _previewExporter = null;
            _previewExporterGeneration = generation;
        }

        public static WriteableBitmap CreateBlurredFrame(WriteableBitmap src, int blurRadius)
        {
            if (blurRadius < 1) blurRadius = 1;

            var size = src.PixelSize;
            var outBmp = new WriteableBitmap(
                size,
                new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Premul);
            using var outputOwnership = new BitmapOwnership(outBmp);

            int w = size.Width;
            int h = size.Height;
            if (w <= 0 || h <= 0)
            {
                outputOwnership.Detach();
                return outBmp;
            }

            // Two separable box-blur passes approximate a smooth Gaussian blur
            // without the blocky grid artifacts of a single box pass.
            int passRadius = blurRadius <= 2
                ? blurRadius
                : Math.Max(1, (int)Math.Round(blurRadius * 0.68));
            int passes = blurRadius <= 1 ? 1 : 2;

            using var sfb = src.Lock();
            using var ofb = outBmp.Lock();

            int rowBytes = checked(w * 4);
            int totalBytes = checked(h * rowBytes);
            byte[] bufA = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
            byte[] bufB = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                unsafe
                {
                    byte* sBase = (byte*)sfb.Address;
                    int sStride = sfb.RowBytes;
                    fixed (byte* aBase = bufA)
                    {
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(sBase + y * sStride, aBase + y * rowBytes, rowBytes, rowBytes);
                    }
                }

                for (int pass = 0; pass < passes; pass++)
                {
                    HorizontalBoxBlurParallel(bufA, bufB, w, h, rowBytes, passRadius);
                    VerticalBoxBlurParallel(bufB, bufA, w, h, rowBytes, passRadius);
                }

                unsafe
                {
                    byte* oBase = (byte*)ofb.Address;
                    int oStride = ofb.RowBytes;
                    fixed (byte* aBase = bufA)
                    {
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(aBase + y * rowBytes, oBase + y * oStride, oStride, rowBytes);
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(bufA);
                System.Buffers.ArrayPool<byte>.Shared.Return(bufB);
            }

            outputOwnership.Detach();
            return outBmp;
        }

        private static void HorizontalBoxBlurParallel(
            byte[] src, byte[] dst, int w, int h, int rowBytes, int radius)
        {
            int window = radius * 2 + 1;
            int maxWorkers = Math.Max(1, Environment.ProcessorCount - 1);
            var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = maxWorkers };

            System.Threading.Tasks.Parallel.For(0, h, options, y =>
            {
                int rowOffset = y * rowBytes;
                int sumB = 0, sumG = 0, sumR = 0;
                for (int i = -radius; i <= radius; i++)
                {
                    int xi = i < 0 ? 0 : i >= w ? w - 1 : i;
                    int p = rowOffset + xi * 4;
                    sumB += src[p];
                    sumG += src[p + 1];
                    sumR += src[p + 2];
                }

                for (int x = 0; x < w; x++)
                {
                    int dp = rowOffset + x * 4;
                    dst[dp] = (byte)(sumB / window);
                    dst[dp + 1] = (byte)(sumG / window);
                    dst[dp + 2] = (byte)(sumR / window);
                    dst[dp + 3] = 255;

                    int removeX = x - radius;
                    int addX = x + radius + 1;
                    int remP = rowOffset + (removeX < 0 ? 0 : removeX) * 4;
                    int addP = rowOffset + (addX >= w ? w - 1 : addX) * 4;
                    sumB += src[addP] - src[remP];
                    sumG += src[addP + 1] - src[remP + 1];
                    sumR += src[addP + 2] - src[remP + 2];
                }
            });
        }

        private static void VerticalBoxBlurParallel(
            byte[] src, byte[] dst, int w, int h, int rowBytes, int radius)
        {
            int window = radius * 2 + 1;
            int maxWorkers = Math.Max(1, Environment.ProcessorCount - 1);
            int stripWidth = Math.Max(64, (w + maxWorkers * 2 - 1) / (maxWorkers * 2));
            int stripCount = (w + stripWidth - 1) / stripWidth;
            var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = maxWorkers };

            // Process vertical strips in row-major order so memory access stays cache-friendly.
            System.Threading.Tasks.Parallel.For(0, stripCount, options, strip =>
            {
                int xStart = strip * stripWidth;
                int xEnd = Math.Min(w, xStart + stripWidth);
                int count = xEnd - xStart;
                int[] acc = System.Buffers.ArrayPool<int>.Shared.Rent(count * 3);
                try
                {
                    Array.Clear(acc, 0, count * 3);
                    for (int i = -radius; i <= radius; i++)
                    {
                        int yi = i < 0 ? 0 : i >= h ? h - 1 : i;
                        int rowOffset = yi * rowBytes + xStart * 4;
                        for (int k = 0; k < count; k++)
                        {
                            int p = rowOffset + k * 4;
                            int a = k * 3;
                            acc[a] += src[p];
                            acc[a + 1] += src[p + 1];
                            acc[a + 2] += src[p + 2];
                        }
                    }

                    for (int y = 0; y < h; y++)
                    {
                        int dstRow = y * rowBytes + xStart * 4;
                        int removeY = y - radius;
                        int addY = y + radius + 1;
                        int remRow = (removeY < 0 ? 0 : removeY) * rowBytes + xStart * 4;
                        int addRow = (addY >= h ? h - 1 : addY) * rowBytes + xStart * 4;

                        for (int k = 0; k < count; k++)
                        {
                            int dp = dstRow + k * 4;
                            int a = k * 3;
                            dst[dp] = (byte)(acc[a] / window);
                            dst[dp + 1] = (byte)(acc[a + 1] / window);
                            dst[dp + 2] = (byte)(acc[a + 2] / window);
                            dst[dp + 3] = 255;

                            int rp = remRow + k * 4;
                            int ap = addRow + k * 4;
                            acc[a] += src[ap] - src[rp];
                            acc[a + 1] += src[ap + 1] - src[rp + 1];
                            acc[a + 2] += src[ap + 2] - src[rp + 2];
                        }
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<int>.Shared.Return(acc);
                }
            });
        }

        public static WriteableBitmap ComposeMaskedPreviewWithOverlay(
            WriteableBitmap src,
            WriteableBitmap blurred,
            WriteableBitmap editableMask,
            byte[]? staticOverlayAlpha,
            WriteableBitmap? target = null,
            Rect? dirtyRect = null)
        {
            var size = src.PixelSize;
            if (editableMask.PixelSize.Width != size.Width || editableMask.PixelSize.Height != size.Height)
                throw new InvalidOperationException("Mask size must match source size.");
            if (blurred.PixelSize.Width != size.Width || blurred.PixelSize.Height != size.Height)
                throw new InvalidOperationException("Blurred size must match source size.");
            if (staticOverlayAlpha != null && staticOverlayAlpha.Length != checked(size.Width * size.Height))
                throw new InvalidOperationException("Overlay alpha size must match source size.");

            var outBmp = target;
            BitmapOwnership? outputOwnership = null;
            bool fullUpdate = false;
            if (outBmp == null || outBmp.PixelSize.Width != size.Width || outBmp.PixelSize.Height != size.Height)
            {
                outBmp = new WriteableBitmap(
                    size,
                    new Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    Avalonia.Platform.AlphaFormat.Premul);
                outputOwnership = new BitmapOwnership(outBmp);
                fullUpdate = true;
            }
            using var ownedOutput = outputOwnership;

            int w = size.Width;
            int h = size.Height;
            int x0 = 0;
            int y0 = 0;
            int x1 = w - 1;
            int y1 = h - 1;

            if (!fullUpdate && dirtyRect != null)
            {
                var rect = dirtyRect.Value;
                x0 = Math.Clamp((int)Math.Floor(rect.X), 0, w - 1);
                y0 = Math.Clamp((int)Math.Floor(rect.Y), 0, h - 1);
                x1 = Math.Clamp((int)Math.Ceiling(rect.Right) - 1, 0, w - 1);
                y1 = Math.Clamp((int)Math.Ceiling(rect.Bottom) - 1, 0, h - 1);
                if (x1 < x0 || y1 < y0)
                    return outBmp;
            }

            using var sfb = src.Lock();
            using var bfb = blurred.Lock();
            using var mfb = editableMask.Lock();
            using var ofb = outBmp.Lock();

            unsafe
            {
                int sStride = sfb.RowBytes;
                int bStride = bfb.RowBytes;
                int mStride = mfb.RowBytes;
                int oStride = ofb.RowBytes;

                byte* sBase = (byte*)sfb.Address;
                byte* bBase = (byte*)bfb.Address;
                byte* mBase = (byte*)mfb.Address;
                byte* oBase = (byte*)ofb.Address;

                for (int y = y0; y <= y1; y++)
                {
                    byte* sRow = sBase + y * sStride;
                    byte* bRow = bBase + y * bStride;
                    byte* mRow = mBase + y * mStride;
                    byte* oRow = oBase + y * oStride;
                    int overlayRow = y * w;

                    for (int x = x0; x <= x1; x++)
                    {
                        byte a = mRow[x * 4 + 3];
                        if (staticOverlayAlpha != null)
                        {
                            byte staticA = staticOverlayAlpha[overlayRow + x];
                            if (staticA > a) a = staticA;
                        }

                        byte* sP = sRow + x * 4;
                        byte* bP = bRow + x * 4;
                        byte* oP = oRow + x * 4;

                        if (a == 0)
                        {
                            oP[0] = sP[0];
                            oP[1] = sP[1];
                            oP[2] = sP[2];
                            oP[3] = 255;
                        }
                        else if (a == 255)
                        {
                            oP[0] = bP[0];
                            oP[1] = bP[1];
                            oP[2] = bP[2];
                            oP[3] = 255;
                        }
                        else
                        {
                            int inv = 255 - a;
                            oP[0] = (byte)((bP[0] * a + sP[0] * inv + 127) / 255);
                            oP[1] = (byte)((bP[1] * a + sP[1] * inv + 127) / 255);
                            oP[2] = (byte)((bP[2] * a + sP[2] * inv + 127) / 255);
                            oP[3] = 255;
                        }
                    }
                }
            }

            ownedOutput?.Detach();
            return outBmp;
        }

        public static WriteableBitmap ComposeMaskedPreview(
            WriteableBitmap src,
            WriteableBitmap blurred,
            WriteableBitmap mask,
            WriteableBitmap? target = null,
            Rect? dirtyRect = null)
        {
            var size = src.PixelSize;
            if (mask.PixelSize.Width != size.Width || mask.PixelSize.Height != size.Height)
                throw new InvalidOperationException("Mask size must match source size.");
            if (blurred.PixelSize.Width != size.Width || blurred.PixelSize.Height != size.Height)
                throw new InvalidOperationException("Blurred size must match source size.");

            var outBmp = target;
            BitmapOwnership? outputOwnership = null;
            bool fullUpdate = false;
            if (outBmp == null || outBmp.PixelSize.Width != size.Width || outBmp.PixelSize.Height != size.Height)
            {
                outBmp = new WriteableBitmap(
                    size,
                    new Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    Avalonia.Platform.AlphaFormat.Premul);
                outputOwnership = new BitmapOwnership(outBmp);
                fullUpdate = true;
            }
            using var ownedOutput = outputOwnership;

            int w = size.Width;
            int h = size.Height;
            int x0 = 0;
            int y0 = 0;
            int x1 = w - 1;
            int y1 = h - 1;

            if (!fullUpdate && dirtyRect != null)
            {
                var rect = dirtyRect.Value;
                x0 = Math.Clamp((int)Math.Floor(rect.X), 0, w - 1);
                y0 = Math.Clamp((int)Math.Floor(rect.Y), 0, h - 1);
                x1 = Math.Clamp((int)Math.Ceiling(rect.Right) - 1, 0, w - 1);
                y1 = Math.Clamp((int)Math.Ceiling(rect.Bottom) - 1, 0, h - 1);
                if (x1 < x0 || y1 < y0)
                    return outBmp;
            }

            using var sfb = src.Lock();
            using var bfb = blurred.Lock();
            using var mfb = mask.Lock();
            using var ofb = outBmp.Lock();

            unsafe
            {
                int sStride = sfb.RowBytes;
                int bStride = bfb.RowBytes;
                int mStride = mfb.RowBytes;
                int oStride = ofb.RowBytes;

                byte* sBase = (byte*)sfb.Address;
                byte* bBase = (byte*)bfb.Address;
                byte* mBase = (byte*)mfb.Address;
                byte* oBase = (byte*)ofb.Address;

                for (int y = y0; y <= y1; y++)
                {
                    byte* sRow = sBase + y * sStride;
                    byte* bRow = bBase + y * bStride;
                    byte* mRow = mBase + y * mStride;
                    byte* oRow = oBase + y * oStride;

                    for (int x = x0; x <= x1; x++)
                    {
                        byte a = mRow[x * 4 + 3];
                        byte* sP = sRow + x * 4;
                        byte* bP = bRow + x * 4;
                        byte* oP = oRow + x * 4;

                        if (a == 0)
                        {
                            oP[0] = sP[0];
                            oP[1] = sP[1];
                            oP[2] = sP[2];
                            oP[3] = 255;
                        }
                        else if (a == 255)
                        {
                            oP[0] = bP[0];
                            oP[1] = bP[1];
                            oP[2] = bP[2];
                            oP[3] = 255;
                        }
                        else
                        {
                            int inv = 255 - a;
                            oP[0] = (byte)((bP[0] * a + sP[0] * inv + 127) / 255);
                            oP[1] = (byte)((bP[1] * a + sP[1] * inv + 127) / 255);
                            oP[2] = (byte)((bP[2] * a + sP[2] * inv + 127) / 255);
                            oP[3] = 255;
                        }
                    }
                }
            }

            ownedOutput?.Detach();
            return outBmp;
        }

        public static WriteableBitmap CreateBlurPreview(
            WriteableBitmap src,
            WriteableBitmap mask,
            int blurRadius,
            IReadOnlyList<Rect>? faces = null)
        {
            if (blurRadius < 1) blurRadius = 1;

            var size = src.PixelSize;
            if (mask.PixelSize.Width != size.Width || mask.PixelSize.Height != size.Height)
                throw new InvalidOperationException("Mask size must match source size.");

            var outBmp = new WriteableBitmap(
                size,
                new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Premul);
            using var outputOwnership = new BitmapOwnership(outBmp);

            CopyBitmap(src, outBmp);

            using (var framebuffer = outBmp.Lock())
            {
                unsafe
                {
                    AVFrame frame = default;
                    frame.width = size.Width;
                    frame.height = size.Height;
                    frame.format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
                    frame.data[0] = (byte*)framebuffer.Address;
                    frame.linesize[0] = framebuffer.RowBytes;

                    var exporter = GetCachedRenderer();
                    exporter.ApplyMaskAndBlur(&frame, mask, blurRadius, faces);
                }
            }

            outputOwnership.Detach();
            return outBmp;
        }

        private static MaskedVideoExporter GetCachedRenderer()
        {
            int generation = System.Threading.Volatile.Read(ref _rendererGeneration);
            if (_previewExporter == null || _previewExporterGeneration != generation)
            {
                _previewExporter = new MaskedVideoExporter();
                _previewExporterGeneration = generation;
            }

            return _previewExporter;
        }

        private static void CopyBitmap(WriteableBitmap source, WriteableBitmap destination)
        {
            using var sourceBuffer = source.Lock();
            using var destinationBuffer = destination.Lock();

            unsafe
            {
                int rowBytes = Math.Min(sourceBuffer.RowBytes, destinationBuffer.RowBytes);
                byte* sourceBase = (byte*)sourceBuffer.Address;
                byte* destinationBase = (byte*)destinationBuffer.Address;
                for (int y = 0; y < source.PixelSize.Height; y++)
                {
                    Buffer.MemoryCopy(
                        sourceBase + y * sourceBuffer.RowBytes,
                        destinationBase + y * destinationBuffer.RowBytes,
                        destinationBuffer.RowBytes,
                        rowBytes);
                }
            }
        }

        private sealed class BitmapOwnership : IDisposable
        {
            private WriteableBitmap? _bitmap;

            internal BitmapOwnership(WriteableBitmap bitmap)
            {
                _bitmap = bitmap;
            }

            internal void Detach()
            {
                _bitmap = null;
            }

            public void Dispose()
            {
                _bitmap?.Dispose();
                _bitmap = null;
            }
        }
    }
}
