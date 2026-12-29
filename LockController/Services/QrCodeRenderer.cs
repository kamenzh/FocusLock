using System.Windows;
using System.Windows.Media;
using QRCoder;

namespace LockController.Services;

public static class QrCodeRenderer
{
    public static bool[][] RenderMatrix(string payload, QRCodeGenerator.ECCLevel eccLevel = QRCodeGenerator.ECCLevel.M)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, eccLevel);

        var source = data.ModuleMatrix;
        var rows = source.Count;
        var matrix = new bool[rows][];

        for (var r = 0; r < rows; r++)
        {
            var rowBits = source[r];
            var cols = rowBits.Count;
            var row = new bool[cols];
            for (var c = 0; c < cols; c++)
            {
                row[c] = rowBits[c];
            }
            matrix[r] = row;
        }

        return matrix;
    }

    public static DrawingImage CreateQrImage(string payload, int extraQuietZoneModules = 1, QRCodeGenerator.ECCLevel eccLevel = QRCodeGenerator.ECCLevel.M)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        ArgumentOutOfRangeException.ThrowIfNegative(extraQuietZoneModules);

        var matrix = RenderMatrix(payload, eccLevel);
        return CreateQrImage(matrix, extraQuietZoneModules);
    }

    public static DrawingImage CreateQrImage(IReadOnlyList<bool[]> matrix, int extraQuietZoneModules = 1)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        ArgumentOutOfRangeException.ThrowIfNegative(extraQuietZoneModules);
        if (matrix.Count == 0)
            throw new ArgumentException("QR matrix cannot be empty.", nameof(matrix));

        var rowCount = matrix.Count;
        var colCount = matrix[0].Length;
        if (colCount == 0)
            throw new ArgumentException("QR matrix rows cannot be empty.", nameof(matrix));

        var totalWidth = colCount + (2 * extraQuietZoneModules);
        var totalHeight = rowCount + (2 * extraQuietZoneModules);

        var group = new DrawingGroup();

        // Always paint a crisp opaque white canvas (including quiet zone) so phone cameras scan reliably in Dark Mode.
        var background = new GeometryDrawing(
            Brushes.White,
            pen: null,
            new RectangleGeometry(new Rect(0, 0, totalWidth, totalHeight)));
        group.Children.Add(background);

        // Merge horizontal dark runs per row into one StreamGeometry to eliminate sub-pixel seams at fractional DPI scaling.
        var darkGeometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = darkGeometry.Open())
        {
            for (var r = 0; r < rowCount; r++)
            {
                var row = matrix[r];
                var c = 0;
                while (c < row.Length)
                {
                    if (!row[c])
                    {
                        c++;
                        continue;
                    }

                    var runStart = c;
                    while (c < row.Length && row[c])
                    {
                        c++;
                    }

                    var x0 = runStart + extraQuietZoneModules;
                    var x1 = c + extraQuietZoneModules;
                    var y0 = r + extraQuietZoneModules;
                    var y1 = y0 + 1;

                    ctx.BeginFigure(new Point(x0, y0), isFilled: true, isClosed: true);
                    ctx.LineTo(new Point(x1, y0), isStroked: false, isSmoothJoin: false);
                    ctx.LineTo(new Point(x1, y1), isStroked: false, isSmoothJoin: false);
                    ctx.LineTo(new Point(x0, y1), isStroked: false, isSmoothJoin: false);
                }
            }
        }
        darkGeometry.Freeze();

        var modulesDrawing = new GeometryDrawing(Brushes.Black, pen: null, darkGeometry);
        group.Children.Add(modulesDrawing);
        group.Freeze();

        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}
