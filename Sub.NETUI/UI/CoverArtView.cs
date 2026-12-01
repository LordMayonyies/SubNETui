using StbImageSharp;
using Terminal.Gui.Drawing;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace Sub.NETUI.UI;

internal sealed record CoverArtImage(int Width, int Height, byte[] Rgb)
{
    public static CoverArtImage Decode(byte[] data)
    {
        var image = ImageResult.FromMemory(data, ColorComponents.RedGreenBlue);
        return new CoverArtImage(image.Width, image.Height, image.Data);
    }
}

internal sealed class CoverArtView : View
{
    private const string UpperHalfBlock = "▀";
    private CoverArtImage? _image;

    public CoverArtImage? Image
    {
        get => _image;
        set
        {
            _image = value;
            SetNeedsDraw();
        }
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        if (_image is not { Width: > 0, Height: > 0 } image || Viewport.Width <= 0 || Viewport.Height <= 0)
        {
            return false;
        }

        int columns = Viewport.Width;
        int pixelRows = Viewport.Height * 2;
        for (int row = 0; row < Viewport.Height; row++)
        {
            Move(0, row);
            for (int column = 0; column < columns; column++)
            {
                Color top = Sample(image, column, row * 2, columns, pixelRows);
                Color bottom = Sample(image, column, row * 2 + 1, columns, pixelRows);
                SetAttribute(new Attribute(top, bottom));
                AddStr(UpperHalfBlock);
            }
        }

        context?.AddDrawnRectangle(ViewportToScreen(Viewport with { X = 0, Y = 0 }));
        return true;
    }

    private static Color Sample(CoverArtImage image, int x, int y, int width, int height)
    {
        int left = x * image.Width / width;
        int right = Math.Max(left + 1, (x + 1) * image.Width / width);
        int top = y * image.Height / height;
        int bottom = Math.Max(top + 1, (y + 1) * image.Height / height);
        long red = 0;
        long green = 0;
        long blue = 0;
        for (int sourceY = top; sourceY < bottom; sourceY++)
        {
            int offset = (sourceY * image.Width + left) * 3;
            for (int sourceX = left; sourceX < right; sourceX++, offset += 3)
            {
                red += image.Rgb[offset];
                green += image.Rgb[offset + 1];
                blue += image.Rgb[offset + 2];
            }
        }

        long count = (long)(right - left) * (bottom - top);
        return new Color((int)(red / count), (int)(green / count), (int)(blue / count));
    }
}
