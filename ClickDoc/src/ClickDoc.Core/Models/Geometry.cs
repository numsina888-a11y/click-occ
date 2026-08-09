namespace ClickDoc.Core.Models;

/// <summary>
/// 整数点。全解决方案统一使用物理像素（device pixels），不使用 WPF DIP。
/// </summary>
public readonly struct PointI : IEquatable<PointI>
{
    public int X { get; init; }
    public int Y { get; init; }

    public PointI(int x, int y)
    {
        X = x;
        Y = y;
    }

    public static PointI Empty => new(0, 0);

    public PointI Offset(int dx, int dy) => new(X + dx, Y + dy);

    public PointI Subtract(PointI other) => new(X - other.X, Y - other.Y);

    public double DistanceTo(PointI other)
    {
        double dx = X - other.X;
        double dy = Y - other.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    public bool Equals(PointI other) => X == other.X && Y == other.Y;

    public override bool Equals(object? obj) => obj is PointI p && Equals(p);

    public override int GetHashCode() => HashCode.Combine(X, Y);

    public override string ToString() => $"({X}, {Y})";

    public static bool operator ==(PointI a, PointI b) => a.Equals(b);

    public static bool operator !=(PointI a, PointI b) => !a.Equals(b);
}

/// <summary>
/// 整数矩形。持久化到 guide.json 时序列化为 [x, y, w, h]（见 RectIJsonConverter）。
/// </summary>
public readonly struct RectI : IEquatable<RectI>
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    public RectI(int x, int y, int width, int height)
    {
        X = x;
        Y = y;
        Width = width < 0 ? 0 : width;
        Height = height < 0 ? 0 : height;
    }

    public static RectI Empty => new(0, 0, 0, 0);

    public int Left => X;
    public int Top => Y;
    public int Right => X + Width;
    public int Bottom => Y + Height;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public PointI Center => new(X + (Width / 2), Y + (Height / 2));

    public long Area => (long)Width * Height;

    public static RectI FromLtrb(int left, int top, int right, int bottom)
        => new(left, top, right - left, bottom - top);

    public static RectI FromCenter(PointI center, int width, int height)
        => new(center.X - (width / 2), center.Y - (height / 2), width, height);

    /// <summary>向外扩张（负值收缩）。宽高不会小于 0。</summary>
    public RectI Inflate(int dx, int dy)
    {
        int nx = X - dx;
        int ny = Y - dy;
        int nw = Width + (dx * 2);
        int nh = Height + (dy * 2);
        if (nw < 0)
        {
            nx = X + (Width / 2);
            nw = 0;
        }

        if (nh < 0)
        {
            ny = Y + (Height / 2);
            nh = 0;
        }

        return new RectI(nx, ny, nw, nh);
    }

    /// <summary>把自身限制在 bounds 内：先夹尺寸，再平移，最后必要时裁剪。</summary>
    public RectI ClampTo(RectI bounds)
    {
        if (bounds.IsEmpty)
        {
            return this;
        }

        int w = Math.Min(Width, bounds.Width);
        int h = Math.Min(Height, bounds.Height);
        int x = Math.Clamp(X, bounds.Left, Math.Max(bounds.Left, bounds.Right - w));
        int y = Math.Clamp(Y, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - h));
        return new RectI(x, y, w, h);
    }

    public bool Contains(PointI p) => p.X >= X && p.X < Right && p.Y >= Y && p.Y < Bottom;

    public bool Contains(RectI other)
        => other.X >= X && other.Y >= Y && other.Right <= Right && other.Bottom <= Bottom;

    public bool IntersectsWith(RectI other)
        => other.X < Right && X < other.Right && other.Y < Bottom && Y < other.Bottom;

    public RectI Intersect(RectI other)
    {
        int left = Math.Max(X, other.X);
        int top = Math.Max(Y, other.Y);
        int right = Math.Min(Right, other.Right);
        int bottom = Math.Min(Bottom, other.Bottom);
        return right <= left || bottom <= top ? Empty : FromLtrb(left, top, right, bottom);
    }

    public RectI Union(RectI other)
    {
        if (IsEmpty)
        {
            return other;
        }

        if (other.IsEmpty)
        {
            return this;
        }

        return FromLtrb(
            Math.Min(X, other.X),
            Math.Min(Y, other.Y),
            Math.Max(Right, other.Right),
            Math.Max(Bottom, other.Bottom));
    }

    public RectI Offset(int dx, int dy) => new(X + dx, Y + dy, Width, Height);

    public RectI Scale(double factor)
        => new(
            (int)Math.Round(X * factor),
            (int)Math.Round(Y * factor),
            (int)Math.Round(Width * factor),
            (int)Math.Round(Height * factor));

    /// <summary>相对某个原点做平移（图像坐标 = 屏幕坐标 - MonitorOrigin）。</summary>
    public RectI Translate(PointI origin) => new(X - origin.X, Y - origin.Y, Width, Height);

    public bool Equals(RectI other)
        => X == other.X && Y == other.Y && Width == other.Width && Height == other.Height;

    public override bool Equals(object? obj) => obj is RectI r && Equals(r);

    public override int GetHashCode() => HashCode.Combine(X, Y, Width, Height);

    public override string ToString() => $"[{X}, {Y}, {Width}, {Height}]";

    public static bool operator ==(RectI a, RectI b) => a.Equals(b);

    public static bool operator !=(RectI a, RectI b) => !a.Equals(b);
}
