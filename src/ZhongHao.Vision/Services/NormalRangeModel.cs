using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using LocVision.Imaging;
using System.IO;

namespace ZhongHao.Vision.Services;

// Learn a robust per-pixel range from a series of registered good samples.
internal sealed partial class NormalRangeModel
{
    private const int MaxPixels = 64 * 1024 * 1024;
    private static int ValidateSize(int width, int height)
    {
        if (width < 16 || height < 16 || (long)width * height > MaxPixels)
            throw new InvalidDataException("良品对比图像的宽高应至少为 16 像素，总像素不超过 64 Mi。");
        return width * height;
    }
    internal sealed record Gray(int Width, int Height, byte[] Pixels)
    {
        public static Gray From(VisionObject image)
        {
            VisionOps.CountObj(image, out var count);
            using (count)
                if (count.I != 1) throw new InvalidDataException("每个良品文件只能包含一帧图像。");
            VisionOps.CountChannels(image, out var channels);
            using var n = channels;
            if (channels.I != 1) throw new InvalidDataException("请设置单一的检测通道。");
            VisionOps.GetImagePointer1(image, out var address, out var type, out var width, out var height);
            using (address) using (type) using (width) using (height)
            {
                if (type.S != "byte") throw new InvalidDataException("需要 8 位灰度通道。");
                byte[] data = new byte[ValidateSize(width.I, height.I)];
                Marshal.Copy(address.IP, data, 0, data.Length);
                GC.KeepAlive(image);
                return new(width.I, height.I, data);
            }
        }
        public VisionObject Image()
        {
            var data = GCHandle.Alloc(Pixels, GCHandleType.Pinned);
            try
            {
                VisionOps.GenImage1(out var image, "byte", Width, Height, data.AddrOfPinnedObject());
                return image;
            }
            finally { data.Free(); }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Sample(double x, double y, int fallback)
        {
            int ix = (int)x, iy = (int)y;
            if (x < 0 || y < 0 || x > Width - 1 || y > Height - 1) return fallback;
            if (ix == Width - 1) ix--;
            if (iy == Height - 1) iy--;
            double fx = x - ix, fy = y - iy;
            int pos = iy * Width + ix;
            return Interpolate(Pixels, pos, Width, fx, fy);
        }
    }

    public Gray Anchor { get; }
    public Gray Low { get; }
    public Gray High { get; }
    public int Count { get; }
    private readonly (double X, double Y, int Value)[] _grid;
    private readonly int _brightnessSamples;

    public NormalRangeModel(Gray anchor, Gray low, Gray high, int count)
    {
        Anchor = anchor;
        Low = low;
        High = high;
        Count = count;
        var grid = new List<(double X, double Y, int Value)>();
        int w = anchor.Width, h = anchor.Height;
        var histogram = new int[256];
        void Include(int x, int y) =>
            grid.Add((x - (w - 1) * .5, y - (h - 1) * .5, anchor.Pixels[y * w + x]));
        for (int y = h / 10; y < h * .9; y += Math.Max(1, h / 32))
        for (int x = w / 10; x < w * .9; x += Math.Max(1, w / 32))
        {
            Include(x, y);
            histogram[grid[^1].Value]++;
        }
        _brightnessSamples = grid.Count;
        // A flat background can make a small defect the only signal on the regular grid.
        // Register on both sides of the strongest edges as well. Keep these additional
        // points out of the brightness estimate to avoid bias from object displacement.
        int band = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            band += histogram[i];
            if (i >= 17) band -= histogram[i - 17];
            if (band * 3 < grid.Count * 2) continue;
            int cellWidth = Math.Max(2, w / 12), cellHeight = Math.Max(2, h / 12);
            for (int top = 1; top < h - 2; top += cellHeight)
            for (int left = 1; left < w - 2; left += cellWidth)
            {
                int dx = 0, dy = 0, u = 0, v = 0, largest = 19;
                int bottom = Math.Min(top + cellHeight, h - 2), right = Math.Min(left + cellWidth, w - 2);
                int stepX = Math.Max(1, cellWidth / 32), stepY = Math.Max(1, cellHeight / 32);
                for (int y = top; y < bottom; y += stepY)
                for (int x = left; x < right; x += stepX)
                {
                    int p = y * w + x;
                    int horizontal = Math.Abs(anchor.Pixels[p] - anchor.Pixels[p + 1]);
                    int vertical = Math.Abs(anchor.Pixels[p] - anchor.Pixels[p + w]);
                    int magnitude = Math.Max(horizontal, vertical);
                    if (magnitude <= largest) continue;
                    largest = magnitude;
                    u = x;
                    v = y;
                    dx = horizontal >= vertical ? 1 : 0;
                    dy = 1 - dx;
                }
                if (dx == 0 && dy == 0) continue;
                Include(u, v);
                Include(u + dx, v + dy);
            }
            break;
        }
        _grid = [.. grid];
    }

    public readonly record struct Pose(double X, double Y, double Degrees, int Offset, double Error);
    public Pose Align(Gray candidate, int shift, double degrees, bool normalize)
    {
        if (Math.Abs(candidate.Width - Anchor.Width) > Anchor.Width * .1 || Math.Abs(candidate.Height - Anchor.Height) > Anchor.Height * .1)
            throw new InvalidDataException($"图像尺寸 {candidate.Width}×{candidate.Height} 与良品基准 {Anchor.Width}×{Anchor.Height} 相差超过 10%，请核对工位或裁切范围。");
        double cx = (candidate.Width-1)*.5, cy = (candidate.Height-1)*.5;
        int offset = 0;
        if (normalize)
        {
            int sum = 0;
            foreach (var (x,y,v) in _grid.AsSpan(0, _brightnessSamples))
                sum += candidate.Sample(x+cx, y+cy, v)-v;
            offset = Math.Clamp((int)Math.Round((double)sum / _brightnessSamples),-25,25);
        }
        var best = new Pose(0, 0, 0, offset, double.PositiveInfinity);
        int bestTotal = int.MaxValue;
        void Test(double tx, double ty, double angle)
        {
            if (Math.Abs(tx) > shift || Math.Abs(ty) > shift || Math.Abs(angle) > degrees) return;
            if (bestTotal == 0 || bestTotal < int.MaxValue && tx == best.X && ty == best.Y && angle == best.Degrees)
                return;
            double c = Math.Cos(angle * Math.PI / 180), s = Math.Sin(angle * Math.PI / 180);
            double px = cx + tx, py = cy + ty;
            int error = 0;
            foreach (var (x, y, v) in _grid)
            {
                int b = candidate.Sample(px + x * c - y * s, py + x * s + y * c, -1000);
                error += Math.Min(Math.Abs(b - v - offset), 48);
                // All remaining contributions are non-negative. Keep the first pose on a tie.
                if (error >= bestTotal) return;
            }
            bestTotal = error;
            best = new(tx, ty, angle, offset, (double)error / _grid.Length);
        }
        Test(0, 0, 0);
        if (bestTotal == 0 || shift == 0 && degrees == 0) return best;
        int stride = Math.Max(1, (shift + 2) / 3);
        // With a few sharp edges the coarse angular search can mimic a skipped
        // integer translation. Compare all axis-aligned shifts before rotating.
        if (_grid.Length != _brightnessSamples && shift > 0)
        {
            for (int y = -shift; y <= shift; y++)
            for (int x = -shift; x <= shift; x++)
                Test(x, y, 0);
        }
        int moves = (shift + stride - 1) / stride;
        double turn = degrees / 2;
        int turns = degrees > 0 ? 2 : 0;
        for (int a = -turns; a <= turns; a++)
        for (int y = -moves; y <= moves; y++)
        for (int x = -moves; x <= moves; x++)
            if (a != 0 || _grid.Length == _brightnessSamples)
                Test(Math.Clamp(x * stride, -shift, shift), Math.Clamp(y * stride, -shift, shift), a * turn);
        for (double d = stride * .5; d >= .24 && bestTotal > 0; d *= .5)
        {
            var center = best;
            turn *= .5;
            int xy = shift > 0 ? 1 : 0;
            int rot = degrees > 0 ? 1 : 0;
            for (int a = -rot; a <= rot; a++)
            for (int y = -xy; y <= xy; y++)
            for (int x = -xy; x <= xy; x++)
                Test(center.X + x * d, center.Y + y * d, center.Degrees + a * turn);
        }
        return best;
    }

    public static NormalRangeModel Learn(IEnumerable<Gray> samples,int shift,double degrees,bool normalize, CancellationToken token)
    {
        using var iterator = samples.GetEnumerator();
        if (!iterator.MoveNext()) throw new ArgumentException("需要良品图片。");
        Gray anchor=iterator.Current;
        int n=anchor.Pixels.Length;
        byte[] lowest=anchor.Pixels.ToArray(), highest=anchor.Pixels.ToArray();
        byte[] low=new byte[n], high=new byte[n];
        Array.Fill(low,(byte)255);
        var model=new NormalRangeModel(anchor,new(anchor.Width,anchor.Height,low),new(anchor.Width,anchor.Height,high),0);
        int count=1;
        while (iterator.MoveNext())
        {
            Gray sample=iterator.Current;
            var pose=model.Align(sample,shift,degrees,normalize);
            if (pose.Error > 32) throw new InvalidDataException("此图与第一张良品差异过大，请核对产品型号、朝向或图像通道。");
            double c=Math.Cos(pose.Degrees*Math.PI/180),s=Math.Sin(pose.Degrees*Math.PI/180);
            double u=(sample.Width-1)*.5+pose.X-(anchor.Width-1)*.5*c+(anchor.Height-1)*.5*s;
            double v=(sample.Height-1)*.5+pose.Y-(anchor.Height-1)*.5*c-(anchor.Width-1)*.5*s;
            for(int y=0,k=0;y<anchor.Height;y++)
            {
                if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                double sx=u-y*s, sy=v+y*c;
                for(int x=0;x<anchor.Width;x++,k++,sx+=c,sy+=s)
                {
                    byte value=(byte)Math.Clamp(sample.Sample(sx,sy,anchor.Pixels[k]+pose.Offset)-pose.Offset,0,255);
                    if (value<=lowest[k]) { low[k]=lowest[k];lowest[k]=value; }
                    else if(value<low[k])low[k]=value;
                    if (value>=highest[k]) { high[k]=highest[k];highest[k]=value; }
                    else if(value>high[k])high[k]=value;
                }
            }
            count++;
        }
        if (count < 3) throw new InvalidDataException("请至少选取 3 张不同的良品图。");
        // With 8 or more samples, drop a single outlier on either side per pixel.
        return new NormalRangeModel(anchor,count>=8?model.Low:new(anchor.Width,anchor.Height,lowest),
            count>=8?model.High:new(anchor.Width,anchor.Height,highest),count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Interpolate(byte[] values, int p, int width, double fx, double fy)
    {
        double a = values[p] + (values[p + 1] - values[p]) * fx;
        p += width;
        double b = values[p] + (values[p + 1] - values[p]) * fx;
        return (int)(a + (b - a) * fy + .5);
    }

    public Gray Deviations(Gray target, Pose pose, string polarity)
    {
        double c=Math.Cos(pose.Degrees*Math.PI/180),s=Math.Sin(pose.Degrees*Math.PI/180);
        double tx=(target.Width-1)*.5+pose.X,ty=(target.Height-1)*.5+pose.Y;
        double u=(Anchor.Width-1)*.5-tx*c-ty*s, v=(Anchor.Height-1)*.5-ty*c+tx*s;
        var diff=new byte[target.Pixels.Length];
        bool dark = polarity != "Light", light = polarity != "Dark";
        byte[] lows = Low.Pixels, highs = High.Pixels, pixels = target.Pixels;
        int width = Anchor.Width, maxX = width - 1, maxY = Anchor.Height - 1;
        if (pose.Degrees == 0 && u == (int)u && v == (int)v)
        {
            // Fixed fixtures and integer translations need no resampling.
            int x0 = Math.Max(0, -(int)u), x1 = Math.Min(target.Width, width - (int)u);
            int y0 = Math.Max(0, -(int)v), y1 = Math.Min(target.Height, Anchor.Height - (int)v);
            for (int y = y0; y < y1; y++)
            {
                int k = y * target.Width + x0, p = (y + (int)v) * width + x0 + (int)u;
                for (int x = x0; x < x1; x++, k++, p++)
                {
                    int b = pixels[k] - pose.Offset;
                    diff[k] = (byte)Math.Clamp(Math.Max(dark ? lows[p] - b : 0, light ? b - highs[p] : 0), 0, 255);
                }
            }
            return new(target.Width, target.Height, diff);
        }
        for(int y=0,k=0;y<target.Height;y++)
        {
            double sx=u+y*s, sy=v+y*c;
            for(int x=0;x<target.Width;x++,k++,sx+=c,sy-=s)
            {
                if (sx < 0 || sy < 0 || sx > maxX || sy > maxY) continue;
                int ix = Math.Min((int)sx, maxX - 1), iy = Math.Min((int)sy, maxY - 1);
                int p = iy * width + ix;
                double fx = sx - ix, fy = sy - iy;
                int b = pixels[k] - pose.Offset;
                int darker = dark ? Interpolate(lows, p, width, fx, fy) - b : 0;
                int lighter = light ? b - Interpolate(highs, p, width, fx, fy) : 0;
                int delta=Math.Max(darker, lighter);
                diff[k]=(byte)Math.Clamp(delta,0,255);
            }
        }
        return new(target.Width,target.Height,diff);
    }
}
