using System.Globalization;

namespace HyperPlot.Tests;

/// <summary>
/// The projection of design §13.2 written another way, in <see cref="decimal"/>: a product of 4×4 matrices made one by one
/// (box, two rotations, the move to the distance d, the frustum), with sines by their series. The code writes the product's
/// elements in closed form, divided by d, in <see cref="double"/>.
/// </summary>
internal static class CameraReference
{
    private const decimal Root3 = 1.7320508075688772935274463415m;

    /// <summary>Returns the pixel and the depth of a point of the box's coordinates.</summary>
    public static (decimal X, decimal Y, decimal Depth) Project(in Camera3D camera, int width, int height, decimal[] point)
    {
        var (sinA, cosA) = SinCos(Exact(Math.IEEERemainder(camera.Azimuth, Math.Tau)));
        var (sinE, cosE) = SinCos(Exact(camera.Elevation));

        // Turn the camera's azimuth to −y, tilt its elevation down to the horizon, then look along −z with y up.
        decimal[,] turn =
        {
            { -sinA, cosA, 0, 0 },
            { -cosA, -sinA, 0, 0 },
            { 0, 0, 1, 0 },
            { 0, 0, 0, 1 },
        };
        decimal[,] tilt =
        {
            { 1, 0, 0, 0 },
            { 0, cosE, -sinE, 0 },
            { 0, sinE, cosE, 0 },
            { 0, 0, 0, 1 },
        };
        decimal[,] look =
        {
            { 1, 0, 0, 0 },
            { 0, 0, 1, 0 },
            { 0, -1, 0, 0 },
            { 0, 0, 0, 1 },
        };
        var view = Product(look, Product(tilt, turn));
        var (acrossX, acrossY) = width <= height ? (1m, (decimal)width / height) : ((decimal)height / width, 1m);
        decimal[,] clip;
        if (camera.Projection.IsOrthographic)
        {
            clip = new[,]
            {
                { acrossX / Root3, 0, 0, 0 },
                { 0, acrossY / Root3, 0, 0 },
                { 0, 0, -1 / (2 * Root3), 0.5m },
                { 0, 0, 0, 1 },
            };
        }
        else
        {
            var (sin, cos) = SinCos(Exact(camera.Projection.FieldOfView) / 2);
            var distance = Root3 / sin;
            var (near, far, focal) = (distance - Root3, distance + Root3, cos / sin);
            decimal[,] away =
            {
                { 1, 0, 0, 0 },
                { 0, 1, 0, 0 },
                { 0, 0, 1, -distance },
                { 0, 0, 0, 1 },
            };
            decimal[,] frustum =
            {
                { focal * acrossX, 0, 0, 0 },
                { 0, focal * acrossY, 0, 0 },
                { 0, 0, -far / (far - near), -far * near / (far - near) },
                { 0, 0, -1, 0 },
            };
            clip = Product(frustum, away);
        }

        var whole = Product(clip, view);
        var p = new decimal[4];
        for (var row = 0; row < 4; row++)
        {
            p[row] = (whole[row, 0] * point[0]) + (whole[row, 1] * point[1]) + (whole[row, 2] * point[2]) + whole[row, 3];
        }

        return ((p[0] / p[3] * width / 2) + (width / 2m), (height / 2m) - (p[1] / p[3] * height / 2), p[2] / p[3]);
    }

    public static (decimal Sin, decimal Cos) SinCos(decimal angle)
    {
        var (sin, cos, term) = (0m, 0m, 1m);
        for (var n = 0; n < 60 && term != 0; n++)
        {
            switch (n % 4)
            {
                case 0:
                    cos += term;
                    break;
                case 1:
                    sin += term;
                    break;
                case 2:
                    cos -= term;
                    break;
                default:
                    sin -= term;
                    break;
            }

            term = term * angle / (n + 1);
        }

        return (sin, cos);
    }

    /// <summary>Returns a double to 28 decimal places; the conversion of the language keeps 15 digits.</summary>
    private static decimal Exact(double value) => decimal.Parse(value.ToString("F28", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static decimal[,] Product(decimal[,] a, decimal[,] b)
    {
        var product = new decimal[4, 4];
        for (var row = 0; row < 4; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                for (var k = 0; k < 4; k++)
                {
                    product[row, column] += a[row, k] * b[k, column];
                }
            }
        }

        return product;
    }
}
