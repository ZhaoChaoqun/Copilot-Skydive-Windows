using Skydive.Core;

var frame = new ScreenshotMap(960, 720, -1920, -240, 1920, 1080);
var cases = new (string Name, ScreenshotMap Map, double X, double Y, DesktopPixel? Expected)[]
{
    ("negative origin", frame, 0, 0, new DesktopPixel(-1920, -240)),
    ("independent scales", frame, 480, 360, new DesktopPixel(-960, 300)),
    ("fractional offsets", frame, 0.75, 1, new DesktopPixel(-1919, -239)),
    ("inside bottom right", frame, 959.75, 719.75, new DesktopPixel(-1, 839)),
    ("downscale", new ScreenshotMap(1600, 900, 1200, 0, 800, 600), 1599, 899, new DesktopPixel(1999, 599)),
    ("left of frame", frame, -0.1, 0, null),
    ("above frame", frame, 0, -0.1, null),
    ("exclusive right", frame, 960, 0, null),
    ("exclusive bottom", frame, 0, 720, null),
    ("not a number", frame, double.NaN, 0, null),
    ("infinite ordinate", frame, 0, double.PositiveInfinity, null),
    ("empty image", frame with { ImageWidth = 0 }, 0, 0, null),
    ("invalid desktop", frame with { DesktopHeight = -1 }, 0, 0, null),
    ("desktop overflow", frame with { DesktopLeft = int.MaxValue }, 0, 0, null),
};

int failures = 0;
foreach (var (name, map, x, y, expected) in cases)
{
    DesktopPixel? actual = map.TryMap(x, y, out var pixel) ? pixel : null;
    if (actual == expected)
        continue;

    failures++;
    Console.Error.WriteLine($"{name}: expected {expected?.ToString() ?? "rejection"}, got {actual?.ToString() ?? "rejection"}");
}

Console.WriteLine($"{cases.Length - failures}/{cases.Length} passed");
return failures == 0 ? 0 : 1;
