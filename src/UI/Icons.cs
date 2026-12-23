using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

// One hand-drawn outline set: 24 x 24 grid, a single stroke width, rounded ends.
internal static class Glyphs
{
    internal const string
        Mouse = "M12,3 A6,6 0 0 1 18,9 V15 A6,6 0 0 1 6,15 V9 A6,6 0 0 1 12,3 Z M12,7 V10.5",
        Keyboard = "M4.5,6 H19.5 A2,2 0 0 1 21.5,8 V16 A2,2 0 0 1 19.5,18 H4.5 A2,2 0 0 1 2.5,16 V8 A2,2 0 0 1 4.5,6 Z M6.5,10 H6.6 M10.2,10 H10.3 M13.8,10 H13.9 M17.4,10 H17.5 M8,14 H16",
        Headset = "M4,14 V12 A8,8 0 0 1 20,12 V14 M4,14 H6.5 A1,1 0 0 1 7.5,15 V19 A1,1 0 0 1 6.5,20 H5.5 A1.5,1.5 0 0 1 4,18.5 Z M20,14 H17.5 A1,1 0 0 0 16.5,15 V19 A1,1 0 0 0 17.5,20 H18.5 A1.5,1.5 0 0 0 20,18.5 Z",
        Speaker = "M8,3 H16 A2,2 0 0 1 18,5 V19 A2,2 0 0 1 16,21 H8 A2,2 0 0 1 6,19 V5 A2,2 0 0 1 8,3 Z M12,11 A3.2,3.2 0 0 1 12,17.4 A3.2,3.2 0 0 1 12,11 Z M12,7 H12.1",
        Gamepad = "M8,6.5 H16 C19,6.5 20.3,9 21,12.5 C21.6,15.5 21.2,18 19.3,18 C17.3,18 16.8,15 14.8,15 H9.2 C7.2,15 6.7,18 4.7,18 C2.8,18 2.4,15.5 3,12.5 C3.7,9 5,6.5 8,6.5 Z M8.5,9.3 V12.3 M7,10.8 H10 M15,12 H15.1 M17,9.8 H17.1",
        Phone = "M8.5,2.5 H15.5 A2,2 0 0 1 17.5,4.5 V19.5 A2,2 0 0 1 15.5,21.5 H8.5 A2,2 0 0 1 6.5,19.5 V4.5 A2,2 0 0 1 8.5,2.5 Z M11,18.3 H13",
        Laptop = "M6,5 H18 A2,2 0 0 1 20,7 V15.5 H4 V7 A2,2 0 0 1 6,5 Z M2,19 H22",
        Ups = "M7,3 H17 A2,2 0 0 1 19,5 V19 A2,2 0 0 1 17,21 H7 A2,2 0 0 1 5,19 V5 A2,2 0 0 1 7,3 Z M12.8,7 L9.6,12.4 H14.4 L11.2,17",
        Other = "M9,5.5 H15 A2,2 0 0 1 17,7.5 V19 A2,2 0 0 1 15,21 H9 A2,2 0 0 1 7,19 V7.5 A2,2 0 0 1 9,5.5 Z M10.5,2.8 H13.5 M10.3,17.5 H13.7 M10.3,14 H13.7",
        // A battery standing in its cradle.
        Spare = "M9.5,5.5 H14.5 A1.5,1.5 0 0 1 16,7 V16.5 H8 V7 A1.5,1.5 0 0 1 9.5,5.5 Z M10.8,2.7 H13.2 M3,13 V18.5 A2,2 0 0 0 5,20.5 H19 A2,2 0 0 0 21,18.5 V13",
        Devices = "M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z",
        Settings = "M4,8 H11.5 M16.5,8 H20 M14,5.5 A2.5,2.5 0 0 1 14,10.5 A2.5,2.5 0 0 1 14,5.5 Z M4,16 H7.5 M12.5,16 H20 M10,13.5 A2.5,2.5 0 0 1 10,18.5 A2.5,2.5 0 0 1 10,13.5 Z",
        Diagnostics = "M3,12 H7 L10,5 L14,19 L17,12 H21",
        Person = "M12,4 A4,4 0 0 1 12,12 A4,4 0 0 1 12,4 Z M4.5,20.5 C4.5,17 8,15 12,15 C16,15 19.5,17 19.5,20.5",
        Spark = "M12,3 L13.9,10.1 L21,12 L13.9,13.9 L12,21 L10.1,13.9 L3,12 L10.1,10.1 Z",
        Add = "M12,5 V19 M5,12 H19",
        Back = "M19,12 H5 M11,6 L5,12 L11,18",
        Refresh = "M19.5,12 A7.5,7.5 0 1 1 17.3,6.7 L19.5,9 M19.5,4.5 V9 H15",
        Delete = "M4.5,7 H19.5 M9.5,7 V4.5 H14.5 V7 M6.5,7 L7.3,20 H16.7 L17.5,7 M10.3,11 V16 M13.7,11 V16";

    internal static readonly string[] KindNames = { "Другое", "Мышь", "Клавиатура", "Наушники", "Колонка", "Геймпад", "Телефон", "Ноутбук", "ИБП" };
    private static readonly string[] kinds = { Other, Mouse, Keyboard, Headset, Speaker, Gamepad, Phone, Laptop, Ups };

    internal static string For(DeviceKind kind) { return kinds[(int)kind]; }
}

// Takes the text color of its surroundings unless a brush is set.
internal sealed class VectorIcon : Viewbox
{
    private readonly Path path = new Path { StrokeThickness = 1.7, StrokeLineJoin = PenLineJoin.Round,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    private string data;

    internal VectorIcon(string glyph, double size)
    {
        Width = Height = size;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
        path.SetBinding(Shape.StrokeProperty, new Binding { Path = new PropertyPath(TextElement.ForegroundProperty),
            RelativeSource = RelativeSource.Self });
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        Child = canvas;
        Data = glyph;
    }

    internal string Data
    {
        set
        {
            if (data == value) return;
            data = value;
            path.Data = string.IsNullOrEmpty(value) ? null : Geometry.Parse(value);
        }
    }

    internal Brush Brush { set { TextElement.SetForeground(this, value); } }
}
