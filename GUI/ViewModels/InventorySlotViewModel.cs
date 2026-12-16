using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MuOnlineConsole.GUI.ViewModels
{
    /// <summary>
    /// Represents a single cell of the inventory grid.
    /// </summary>
    public partial class InventorySlotViewModel : ObservableObject
    {
        public int Slot { get; init; }

        [ObservableProperty] private string _name = string.Empty;
        [ObservableProperty] private string _slotLabel = string.Empty;
        [ObservableProperty] private string _levelText = string.Empty;
        [ObservableProperty] private string _toolTip = string.Empty;
        [ObservableProperty] private IBrush _background = Brushes.Transparent;
        [ObservableProperty] private IBrush _foreground = Brushes.Gainsboro;
        [ObservableProperty] private bool _hasItem;

        // Position/size in the canvas-based inventory grid (in pixels).
        [ObservableProperty] private double _x;
        [ObservableProperty] private double _y;
        [ObservableProperty] private double _width = 52;
        [ObservableProperty] private double _height = 52;
        [ObservableProperty] private double _dragOffsetX;
        [ObservableProperty] private double _dragOffsetY;

        public double CanvasX => X + DragOffsetX;
        public double CanvasY => Y + DragOffsetY;

        partial void OnDragOffsetXChanged(double value) => OnPropertyChanged(nameof(CanvasX));
        partial void OnDragOffsetYChanged(double value) => OnPropertyChanged(nameof(CanvasY));
        partial void OnXChanged(double value) => OnPropertyChanged(nameof(CanvasX));
        partial void OnYChanged(double value) => OnPropertyChanged(nameof(CanvasY));

        // Visual category badge and drag feedback.
        [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _iconImage;
        [ObservableProperty] private string _icon = string.Empty;
        [ObservableProperty] private IBrush _iconBrush = Brushes.Gray;
        [ObservableProperty] private double _itemOpacity = 1.0;
        [ObservableProperty] private IBrush _borderBrush = new SolidColorBrush(Color.Parse("#22FFFFFF"));
    }
}
