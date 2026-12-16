using Avalonia; // Needed for Size, AvaloniaPropertyChangedEventArgs, BindingPriority
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MuOnlineConsole.GUI.ViewModels;
using Microsoft.Extensions.Logging; // Needed for ILogger

namespace MuOnlineConsole.GUI.Views
{
    /// <summary>
    /// The main application window.
    /// </summary>
    public partial class MainWindow : Window
    {
        // Flag to track if the user is actively scrolling the log
        private bool _isUserScrolling = false;
        // Reference to the log ScrollViewer for programmatic scrolling
        private ScrollViewer? _logScrollViewer;
        // Optional logger instance
        private ILogger? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="MainWindow"/> class.
        /// </summary>
        public MainWindow()
        {
            InitializeComponent();

            // Hook DataContext changed event to manage ViewModel event subscriptions
            this.DataContextChanged += MainWindow_DataContextChanged;

            // Hook PropertyChanged event to handle window size changes
            this.PropertyChanged += (sender, e) =>
            {
                // Trigger map scale recalculation when ClientSize or DataContext changes
                // DataContext change is needed to ensure the ViewModel is available
                if ((e.Property.Name == nameof(ClientSize) || e.Property.Name == nameof(DataContext))
                    && DataContext is MainWindowViewModel vm) // Ensure ViewModel is set
                {
                    // Find the container holding the map Canvas
                    var mapContainer = this.FindControl<DockPanel>("MapDockPanel");

                    if (mapContainer == null)
                    {
                        // The control might not be available immediately when DataContext changes
                        _logger?.LogTrace("MapDockPanel not found yet during PropertyChanged for {Property}", e.Property.Name);
                        return;
                    }

                    // Use the actual bounds of the map container to calculate scale
                    var containerBounds = mapContainer.Bounds;
                    _logger?.LogDebug("Calculating MapScale based on MapDockPanel Bounds: {BoundsW}x{BoundsH}", containerBounds.Width, containerBounds.Height);

                    const double mapSizeInTiles = 255.0; // The map size in game tiles (e.g., 256x256, but coordinates are 0-255)

                    // Avoid division by zero or negative sizes
                    if (containerBounds.Width <= 1 || containerBounds.Height <= 1 || mapSizeInTiles <= 0)
                    {
                        _logger?.LogWarning("Invalid container bounds or mapSizeInTiles for scale calculation. Bounds: {W}x{H}", containerBounds.Width, containerBounds.Height);
                        vm.MapScale = 2.1; // Set a default minimum scale
                        return;
                    }

                    double scaleX = containerBounds.Width / mapSizeInTiles;
                    double scaleY = containerBounds.Height / mapSizeInTiles;

                    // Choose the minimum scale to fit the entire map, ensuring it's not too small
                    double bestFitScale = Math.Max(0.1, Math.Min(scaleX, scaleY));

                    _logger?.LogInformation("Recalculating MapScale: Container={W}x{H}, scaleX={sX:F2}, scaleY={sY:F2}, bestFitScale={bScale:F2}",
                        containerBounds.Width, containerBounds.Height, scaleX, scaleY, bestFitScale);

                    // Update the ViewModel's MapScale only if the user has not zoomed manually.
                    if (!vm.UserZoomedMap && Math.Abs(vm.MapScale - bestFitScale) > 0.01)
                    {
                        vm.MapScale = bestFitScale; // This update triggers the VM's OnMapScaleChanged logic
                    }
                    else
                    {
                        _logger?.LogTrace("Skipping MapScale update, change too small ({Old:F2} -> {New:F2})", vm.MapScale, bestFitScale);
                    }
                }
            };

            // Ctrl +/- zoom
            this.AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
            // Ctrl + wheel (and touchpad pinch, which arrives as Ctrl+wheel on Linux)
            this.AddHandler(PointerWheelChangedEvent, OnWindowPointerWheel, RoutingStrategies.Tunnel, handledEventsToo: true);

            // Native pinch gesture: zooms the inventory when the gesture starts over it, the map otherwise.
            try
            {
                this.AddHandler(Gestures.PinchEvent, OnWindowPinch, RoutingStrategies.Tunnel, handledEventsToo: true);
                this.AddHandler(PointerReleasedEvent, (_, _) => _lastPinchScale = 1.0, RoutingStrategies.Tunnel, handledEventsToo: true);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Pinch gestures are not available on this platform.");
            }
            // Drag & drop from inventory/equipment
            this.AddHandler(PointerMovedEvent, OnWindowPointerMoved, RoutingStrategies.Tunnel);

            this.Closed += (_, _) => _touchpadPinch?.Dispose();

            // Hook Loaded event to find controls and perform post-load setup
            this.Loaded += (s, e) =>
            {
                var mapRoot = this.FindControl<Control>("MapRootGrid");
                if (mapRoot != null)
                {
                    mapRoot.PointerWheelChanged += OnMapPointerWheel;
                }

                _logScrollViewer = this.FindControl<ScrollViewer>("LogScrollViewer");
                if (_logScrollViewer != null)
                {
                    // Hook PropertyChanged on the ScrollViewer to detect manual scrolling
                    _logScrollViewer.PropertyChanged += LogScrollViewer_PropertyChanged;
                }

                var scopeList = this.FindControl<ListBox>("ScopeListBox");
                if (scopeList != null)
                {
                    scopeList.AddHandler(PointerReleasedEvent, OnScopePointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
                }

                var mapViewport = this.FindControl<ScrollViewer>("MapViewport");
                if (mapViewport != null)
                {
                    mapViewport.ScrollChanged += MapViewport_ScrollChanged;
                    mapViewport.SizeChanged += (_, e) =>
                    {
                        if (DataContext is MainWindowViewModel vm)
                        {
                            vm.UpdateMapContainerSize(new Size(e.NewSize.Width, e.NewSize.Height));
                            UpdateRulers();
                        }
                    };
                }

                if (OperatingSystem.IsLinux())
                {
                    _touchpadPinch = new MuOnlineConsole.Core.Input.LinuxTouchpadPinch(
                        ratio => Dispatcher.UIThread.Post(() => ApplyDevicePinch(ratio)),
                        info => Console.WriteLine($"[PINCH-DEV] {info}"));
                    _touchpadPinch.Start();
                }

                var titleBar = this.FindControl<Border>("TitleBar");
                if (titleBar != null)
                {
                    titleBar.PointerPressed += TitleBar_PointerPressed;
                }

                // Trigger initial scale calculation after the window is loaded
                // This ensures the container bounds are available
                if (this.DataContext is MainWindowViewModel vm)
                {
                    // Use InvokeAsync to wait for layout pass before calculating scale
                    Dispatcher.UIThread.InvokeAsync(SimulateClientSizeChanged, DispatcherPriority.Background);
                }
            };
        }

        private bool _suppressMapScroll;
        private readonly HashSet<(int X, int Y)> _erasedThisDrag = new();
        private double _lastPinchScale = 1.0;
        private MuOnlineConsole.Core.Input.LinuxTouchpadPinch? _touchpadPinch;
        private DateTime _lastPinchAt = DateTime.MinValue;

        /// <summary>
        /// Zoom from a real two-finger pinch read directly from the touchpad device. Only applies
        /// when this window is focused and the Inventory or Map tab is active.
        /// </summary>
        private void ApplyDevicePinch(double ratio)
        {
            if (!IsActive) return;
            if (DataContext is not MainWindowViewModel vm) return;

            // Throttle: the touchpad reports ~100 frames per second; applying every one hammers
            // the UI (and the renderer) without a visible difference.
            if ((DateTime.UtcNow - _lastPinchAt).TotalMilliseconds < 18) return;
            _lastPinchAt = DateTime.UtcNow;

            var tabs = this.FindControl<TabControl>("MainTabs");
            int index = tabs?.SelectedIndex ?? -1;

            if (index == 2)
            {
                vm.ZoomInventoryBy(ratio);
                Console.WriteLine($"[PINCH-DEV] inventory x{ratio:F3} -> {vm.InventoryScale:F3}");
            }
            else if (index == 5)
            {
                vm.ZoomMapBy(ratio);
                Console.WriteLine($"[PINCH-DEV] map x{ratio:F3} -> {vm.MapScale:F3}");
            }
        }

        private static readonly IBrush DefaultSlotBorder = new SolidColorBrush(Color.Parse("#22FFFFFF"));
        private static readonly IBrush HighlightSlotBorder = new SolidColorBrush(Color.Parse("#FFD24A"));

        private InventorySlotViewModel? _dragItem;
        private bool _dragFromEquipped;
        private Point _dragStart;
        private bool _dragging;
        private Border? _dragGhost;
        private Canvas? _dragOverlay;

        private void OnInventoryItemPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not Control control || control.DataContext is not InventorySlotViewModel slot || !slot.HasItem) return;

            var point = e.GetCurrentPoint(control);
            if (point.Properties.IsRightButtonPressed)
            {
                e.Handled = true;
                ShowInventoryMenu(vm, control, slot, isEquipped: false);
                return;
            }

            _dragItem = slot;
            _dragFromEquipped = false;
            _dragStart = e.GetPosition(this);
            e.Pointer.Capture(control);
        }

        private void OnEquippedItemPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not Control control || control.DataContext is not InventorySlotViewModel slot || !slot.HasItem) return;

            var point = e.GetCurrentPoint(control);
            if (point.Properties.IsRightButtonPressed)
            {
                e.Handled = true;
                ShowInventoryMenu(vm, control, slot, isEquipped: true);
                return;
            }

            _dragItem = slot;
            _dragFromEquipped = true;
            _dragStart = e.GetPosition(this);
            e.Pointer.Capture(control);
        }

        private void OnItemPointerMoved(object? sender, PointerEventArgs e) => OnWindowPointerMoved(sender, e);

        private void OnItemPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            FinishDrag(e.GetPosition(this));
            e.Pointer.Capture(null);
        }

        private void OnWindowPointerMoved(object? sender, PointerEventArgs e)
        {
            if (_dragItem == null) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                FinishDrag(e.GetPosition(this));
                return;
            }

            var position = e.GetPosition(this);
            if (!_dragging)
            {
                if (Math.Abs(position.X - _dragStart.X) < 6 && Math.Abs(position.Y - _dragStart.Y) < 6) return;
                StartGhost();
            }

            MoveGhost(position);
        }

        private void StartGhost()
        {
            if (_dragItem == null) return;
            _dragging = true;
            _dragItem.ItemOpacity = 0.75;
            _dragItem.BorderBrush = HighlightSlotBorder;
        }

        private void MoveGhost(Point position)
        {
            if (_dragItem == null) return;
            _dragItem.DragOffsetX = position.X - _dragStart.X;
            _dragItem.DragOffsetY = position.Y - _dragStart.Y;
        }

        private void FinishDrag(Point position)
        {
            var source = _dragItem;
            var fromEquipped = _dragFromEquipped;
            bool wasDragging = _dragging;

            if (_dragGhost != null)
            {
                _dragOverlay?.Children.Remove(_dragGhost);
                _dragGhost = null;
            }
            if (source != null)
            {
                source.ItemOpacity = 1.0;
                source.DragOffsetX = 0;
                source.DragOffsetY = 0;
                source.BorderBrush = DefaultSlotBorder;
            }

            _dragItem = null;
            _dragging = false;

            if (!wasDragging || source == null) return;
            PerformDrop(source, fromEquipped, position);
        }

        private void PerformDrop(InventorySlotViewModel source, bool fromEquipped, Point position)
        {
            if (DataContext is not MainWindowViewModel vm) return;

            string? container = null;
            InventorySlotViewModel? targetSlot = null;
            var hit = this.InputHitTest(position) as Visual;
            for (var visual = hit; visual != null; visual = visual.GetVisualParent())
            {
                if (visual is Control control)
                {
                    if (targetSlot == null && control.DataContext is InventorySlotViewModel slotVm) targetSlot = slotVm;
                    if (control.Name is "InventoryCanvas" or "EquippedGrid" or "MapRootGrid" or "VaultCanvas" or "VaultPopupCanvas")
                    {
                        container = control.Name;
                        break;
                    }
                }
            }

            Console.WriteLine($"[DND] drop container={container ?? "none"} target={targetSlot?.Slot} source={source.Slot} equipped={fromEquipped}");

            switch (container)
            {
                case "EquippedGrid" when targetSlot != null && !fromEquipped:
                    _ = vm.SendCommandAsync($"equip {source.Slot} {targetSlot.Slot}");
                    break;

                case "InventoryCanvas":
                    var canvas = this.FindControl<Canvas>("InventoryCanvas");
                    if (canvas == null) break;
                    var canvasPoint = this.TranslatePoint(position, canvas) ?? position;
                    int column = (int)(canvasPoint.X / MainWindowViewModel.InventoryCellSize);
                    int row = (int)(canvasPoint.Y / MainWindowViewModel.InventoryCellSize);
                    if (column < 0 || column > 7 || row < 0) break;
                    int targetSlotIndex = 12 + (row * 8) + column;
                    _ = vm.SendCommandAsync(fromEquipped
                        ? $"unequip {source.Slot} {targetSlotIndex}"
                        : $"moveitem {source.Slot} {targetSlotIndex}");
                    break;

                case "VaultCanvas" when !fromEquipped:
                case "VaultPopupCanvas" when !fromEquipped:
                    _ = vm.SendCommandAsync($"deposit {source.Slot}");
                    break;

                case "MapRootGrid" when !fromEquipped:
                    var map = this.FindControl<Control>("MapRootGrid");
                    var baseImage = this.FindControl<Image>("MapBaseImage");
                    if (map == null || baseImage == null) break;
                    var mapPoint = this.TranslatePoint(position, map) ?? position;
                    var imageOrigin = baseImage.TranslatePoint(new Point(0, 0), map) ?? new Point(0, 0);
                    vm.DropItemOnMap((byte)source.Slot, mapPoint.X - imageOrigin.X, mapPoint.Y - imageOrigin.Y);
                    break;
            }
        }

        private double _lastMapScale = double.NaN;

        /// <summary>Centers the map scroll view on a point given in map pixels.</summary>

        private bool CenterMapOn(double mapX, double mapY)
        {
            var viewport = this.FindControl<ScrollViewer>("MapViewport");
            if (viewport == null || viewport.Viewport.Width <= 1 || viewport.Viewport.Height <= 1) return false;

            // The extent is stale right after a zoom/scale change; force a layout pass so the
            // clamp uses the new map size instead of centering against the old one.
            viewport.UpdateLayout();

            double contentX = mapX;
            double contentY = mapY;
            double offsetX = Math.Clamp(contentX - (viewport.Viewport.Width / 2), 0, Math.Max(0, viewport.Extent.Width - viewport.Viewport.Width));
            double offsetY = Math.Clamp(contentY - (viewport.Viewport.Height / 2), 0, Math.Max(0, viewport.Extent.Height - viewport.Viewport.Height));

            _suppressMapScroll = true;
            viewport.Offset = new Vector(offsetX, offsetY);
            Dispatcher.UIThread.Post(() => _suppressMapScroll = false, DispatcherPriority.Background);
            Dispatcher.UIThread.Post(UpdateRulers, DispatcherPriority.Background);
            return true;
        }

        private bool CenterMapOnPlayer()
        {
            if (DataContext is not MainWindowViewModel vm) return false;
            var player = vm.PlayerMapPoint;
            return CenterMapOn(player.X, player.Y);
        }

        private void OnFollowToggleClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not ToggleButton { IsChecked: true }) return;

            _initialCenterDone = true;
            CenterMapOnPlayer();
        }

        private void OnCenterMapClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            vm.FollowMapPlayer = false;
            CenterMapOnPlayer();
            _initialCenterDone = true;
        }

        private bool _initialCenterDone;

        private void ViewModel_MapCenterRequested(object? sender, (double X, double Y) position)
        {
            if (DataContext is not MainWindowViewModel vm) return;

            // Follow is off by default: walking must not yank the camera back to the player.
            // We only center once (login / first time the map is shown) or when the user asks.
            if (vm.FollowMapPlayer || !_initialCenterDone)
            {
                if (CenterMapOn(position.X, position.Y))
                {
                    _initialCenterDone = true;
                }
            }
        }

        /// <summary>Rebuilds the top/left coordinate rulers for the current zoom and scroll.</summary>
        private void UpdateRulers()
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var viewport = this.FindControl<ScrollViewer>("MapViewport");
            if (viewport == null) return;
            vm.UpdateMapRulers(viewport.Offset.X, viewport.Offset.Y, viewport.Viewport.Width, viewport.Viewport.Height);
        }

        private void ViewModel_MapPanRequested(object? sender, (double Dx, double Dy) delta)
        {
            var viewport = this.FindControl<ScrollViewer>("MapViewport");
            if (viewport == null) return;

            _suppressMapScroll = true;
            viewport.Offset = new Vector(
                Math.Clamp(viewport.Offset.X + delta.Dx, 0, Math.Max(0, viewport.Extent.Width - viewport.Viewport.Width)),
                Math.Clamp(viewport.Offset.Y + delta.Dy, 0, Math.Max(0, viewport.Extent.Height - viewport.Viewport.Height)));
            Dispatcher.UIThread.Post(() => _suppressMapScroll = false, DispatcherPriority.Background);
            Dispatcher.UIThread.Post(UpdateRulers, DispatcherPriority.Background);
        }

        private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(MainWindowViewModel.MapScale)) return;
            if (DataContext is not MainWindowViewModel vm) return;

            double newScale = vm.MapScale;
            double oldScale = _lastMapScale;
            _lastMapScale = newScale;
            if (double.IsNaN(oldScale) || oldScale <= 0.01 || Math.Abs(newScale - oldScale) < 0.001) return;

            Dispatcher.UIThread.Post(() =>
            {
                this.FindControl<ScrollViewer>("MapViewport")?.UpdateLayout();
                UpdateRulers();
            }, DispatcherPriority.Background);

            if (vm.FollowMapPlayer)
            {
                var player = vm.PlayerMapPoint;
                Dispatcher.UIThread.Post(() =>
                {
                    var vp = this.FindControl<ScrollViewer>("MapViewport");
                    vp?.UpdateLayout();
                    CenterMapOn(player.X, player.Y);
                }, DispatcherPriority.Loaded);
                return;
            }

            var viewport = this.FindControl<ScrollViewer>("MapViewport");
            if (viewport == null) return;

            // Keep the same map point under the viewport's top-left corner while the map scales.
            double ratio = newScale / oldScale;
            var target = new Vector(viewport.Offset.X * ratio, viewport.Offset.Y * ratio);
            Dispatcher.UIThread.Post(() =>
            {
                _suppressMapScroll = true;
                viewport.Offset = new Vector(
                    Math.Clamp(target.X, 0, Math.Max(0, viewport.Extent.Width - viewport.Viewport.Width)),
                    Math.Clamp(target.Y, 0, Math.Max(0, viewport.Extent.Height - viewport.Viewport.Height)));
                Dispatcher.UIThread.Post(() => _suppressMapScroll = false, DispatcherPriority.Background);
            }, DispatcherPriority.Loaded);
        }

        private void MapViewport_ScrollChanged(object? sender, ScrollChangedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            UpdateRulers();
            if (_suppressMapScroll) return;

            // A zoom or a window resize changes the extent. If the player is being followed, wait for
            // the new layout and center again (the extent is only known after the layout pass).
            if (Math.Abs(e.ExtentDelta.X) > 0.01 || Math.Abs(e.ExtentDelta.Y) > 0.01)
            {
                if (vm.FollowMapPlayer || !_initialCenterDone)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        this.FindControl<ScrollViewer>("MapViewport")?.UpdateLayout();
                        if (CenterMapOnPlayer()) _initialCenterDone = true;
                    }, DispatcherPriority.Background);
                }

                return;
            }

            if (Math.Abs(e.OffsetDelta.X) < 0.01 && Math.Abs(e.OffsetDelta.Y) < 0.01) return;

            vm.FollowMapPlayer = false;
            _logger?.LogInformation("CAMERA manual scroll delta=({DX:F0},{DY:F0}); follow disabled.", e.OffsetDelta.X, e.OffsetDelta.Y);
        }

        private void ShowMapTileMenu(MainWindowViewModel vm, int tileX, int tileY, Control anchor, Point position)
        {
            var flyout = new MenuFlyout();

            void Add(string header, Action action, bool separatorAfter = false)
            {
                var item = new MenuItem { Header = header };
                item.Click += (_, _) => action();
                flyout.Items.Add(item);
                if (separatorAfter) flyout.Items.Add(new Separator());
            }

            Add($"Caminar a ({tileX},{tileY})", () => _ = vm.SendCommandAsync($"walkto {tileX} {tileY}"));
            Add("Centrar en el personaje", () =>
            {
                vm.FollowMapPlayer = false;
                CenterMapOnPlayer();
                _initialCenterDone = true;
            }, separatorAfter: true);
            Add($"Marcar ({tileX},{tileY}) como bloqueado", () => _ = vm.SendCommandAsync($"block {tileX} {tileY}"));
            Add($"Desmarcar ({tileX},{tileY})", () => _ = vm.SendCommandAsync($"unblock {tileX} {tileY}"));
            Add("Mostrar estado", () => _ = vm.SendCommandAsync("state"));

            if (this.FindControl<Canvas>("MapMenuAnchorLayer") is { } layer)
            {
                var dot = new Border { Width = 1, Height = 1 };
                Canvas.SetLeft(dot, position.X);
                Canvas.SetTop(dot, position.Y);
                layer.Children.Add(dot);
                flyout.Closed += (_, _) => layer.Children.Remove(dot);
                flyout.ShowAt(dot);
            }
            else
            {
                flyout.ShowAt(anchor);
            }
        }

        /// <summary>Merchant cell click: asks before buying the selected store item.</summary>
        private void OnStoreItemPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not Control control || control.DataContext is not NpcStoreItemViewModel item) return;

            e.Handled = true;
            var flyout = new MenuFlyout();
            var buy = new MenuItem { Header = $"Comprar {item.Name}" };
            buy.Click += (_, _) => _ = vm.SendCommandAsync($"buy {item.Slot}");
            flyout.Items.Add(buy);
            flyout.Items.Add(new MenuItem { Header = item.Details, IsEnabled = false });
            flyout.ShowAt(control);
        }

        /// <summary>Vault cell click: offers withdrawing the item back to the inventory.</summary>
        private void OnVaultItemPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not Control control || control.DataContext is not VaultItemViewModel item) return;

            e.Handled = true;
            var flyout = new MenuFlyout();

            var withdraw = new MenuItem { Header = $"Retirar {item.Name} al inventario" };
            withdraw.Click += (_, _) => _ = vm.SendCommandAsync($"withdraw {item.Slot}");
            flyout.Items.Add(withdraw);

            var close = new MenuItem { Header = "Cerrar el vault" };
            close.Click += (_, _) => _ = vm.SendCommandAsync("closenpc");
            flyout.Items.Add(close);

            flyout.ShowAt(control);
        }

        private void ShowInventoryMenu(MainWindowViewModel vm, Control anchor, InventorySlotViewModel slot, bool isEquipped)
        {
            var flyout = new MenuFlyout();

            if (isEquipped)
            {
                var unequip = new MenuItem { Header = "Unequip" };
                unequip.Click += (_, _) => _ = vm.SendCommandAsync($"unequip {slot.Slot}");
                flyout.Items.Add(unequip);
            }
            else
            {
                var equip = new MenuItem { Header = "Equip" };
                equip.Click += (_, _) => _ = vm.SendCommandAsync($"equip {slot.Slot}");
                flyout.Items.Add(equip);

                var use = new MenuItem { Header = "Use" };
                use.Click += (_, _) => _ = vm.SendCommandAsync($"use {slot.Slot}");
                flyout.Items.Add(use);

                var sell = new MenuItem { Header = "Vender al mercader" };
                sell.Click += (_, _) => _ = vm.SendCommandAsync($"sell {slot.Slot}");
                flyout.Items.Add(sell);

                var stash = new MenuItem { Header = "Guardar en el vault" };
                stash.Click += (_, _) => _ = vm.SendCommandAsync($"deposit {slot.Slot}");
                flyout.Items.Add(stash);

                var drop = new MenuItem { Header = "Tirar al piso" };
                drop.Click += (_, _) => _ = vm.SendCommandAsync($"drop {slot.Slot}");
                flyout.Items.Add(drop);
            }

            flyout.ShowAt(anchor);
        }

        /// <summary>
        /// Clicking a row of the Scope tab performs the action for that object type
        /// (pickup item, attack monster, talk to NPC, follow player).
        /// </summary>
        private void OnScopePointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (e.InitialPressMouseButton != MouseButton.Left) return;

            for (var visual = e.Source as Visual; visual != null; visual = visual.GetVisualParent())
            {
                if (visual is Control control && control.DataContext is ScopeItemViewModel row)
                {
                    Console.WriteLine($"[SCOPE] menu row {row.Kind}: {row.Name} id={row.Id}");
                    ShowScopeMenu(vm, row, control);
                    break;
                }
            }
        }

        /// <summary>Shows the actions available for the clicked scope/map object.</summary>
        private void ShowScopeMenu(MainWindowViewModel vm, ScopeItemViewModel row, Control anchor, Point? position = null)
        {
            vm.SelectedScopeItem = row;
            vm.IsScopeMenuOpen = true;
            var flyout = new MenuFlyout();
            flyout.Closed += (_, _) => vm.IsScopeMenuOpen = false;

            void Add(string header, string command)
            {
                var item = new MenuItem { Header = header };
                item.Click += (_, _) => _ = vm.SendCommandAsync(command);
                flyout.Items.Add(item);
            }

            void AddAction(string header, Action action)
            {
                var item = new MenuItem { Header = header };
                item.Click += (_, _) => action();
                flyout.Items.Add(item);
            }

            if (row.IsMonster)
            {
                Add("Ataque normal", $"engage {row.Id} basic");
                Add($"Ataque con skill: {vm.SelectedSkillName}", $"engage {row.Id} skill");
                flyout.Items.Add(new Separator());
            }
            else if (row.IsItem || row.IsMoney)
            {
                Add("Levantar", $"pickup {row.RawId}");
                flyout.Items.Add(new Separator());
            }
            else if (row.IsNpc)
            {
                Add("Hablar", $"talk {row.Id}");
                if (row.IsMerchant) Add("Abrir tienda", $"talk {row.Id}");
                if (row.TypeNumber is 240 or 241) Add("Abrir vault", "vault");
                flyout.Items.Add(new Separator());
            }
            else if (row.IsPlayer)
            {
                Add($"Trade con {row.Name}", $"trade {row.Id}");
                Add($"Invitar a party: {row.Name}", $"partyinvite {row.Id}");
                AddAction($"Susurrar a {row.Name}", () => FocusWhisper(vm, row.Name));
                Add($"Seguir a {row.Name}", $"follow {row.Name}");
                flyout.Items.Add(new Separator());
            }

            Add("Caminar hasta acá", $"walkto {row.X} {row.Y}");

            if (position != null && this.FindControl<Canvas>("MapMenuAnchorLayer") is { } layer)
            {
                // Anchor the flyout at the click position inside the map.
                var dot = new Border { Width = 1, Height = 1 };
                Canvas.SetLeft(dot, position.Value.X);
                Canvas.SetTop(dot, position.Value.Y);
                layer.Children.Add(dot);
                flyout.Closed += (_, _) => layer.Children.Remove(dot);
                flyout.ShowAt(dot);
            }
            else
            {
                flyout.ShowAt(anchor);
            }
        }

        /// <summary>Puts the whisper command in the input box and focuses it.</summary>
        private void FocusWhisper(MainWindowViewModel vm, string playerName)
        {
            vm.InputText = $"whisper {playerName} ";
            var input = this.FindControl<TextBox>("CommandInput");
            if (input != null)
            {
                input.Focus();
                input.CaretIndex = vm.InputText.Length;
            }
        }

        private void OnSellItemClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm && sender is Button { DataContext: NpcStoreItemViewModel item })
            {
                _ = vm.SendCommandAsync($"sell {item.Slot}");
            }
        }

        private void OnNpcOptionClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm && sender is Button { DataContext: NpcOptionViewModel option })
            {
                _ = vm.SendCommandAsync(option.Command);
            }
        }

        private void OnBuyStoreItemClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm && sender is Button { DataContext: NpcStoreItemViewModel item })
            {
                _ = vm.SendCommandAsync($"buy {item.Slot}");
            }
        }

        private void OnWithdrawVaultClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is Button { Tag: byte slot })
            {
                _ = vm.SendCommandAsync($"withdraw {slot}");
            }
        }

        private void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;

            if (e.Key == Key.Escape && !vm.IsScopeMenuOpen)
            {
                vm.StopAllCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

            if (e.Key is Key.OemPlus or Key.Add)
            {
                vm.ZoomInMapCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key is Key.OemMinus or Key.Subtract)
            {
                vm.ZoomOutMapCommand.Execute(null);
                e.Handled = true;
            }
        }

        private void OnMapPointerWheel(object? sender, PointerWheelEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

            e.Handled = true;
            if (e.Delta.Y > 0) vm.ZoomInMapCommand.Execute(null);
            else if (e.Delta.Y < 0) vm.ZoomOutMapCommand.Execute(null);
        }

        /// <summary>
        /// Window-level Ctrl+wheel handler: zooms the inventory when the pointer is over it and the
        /// map otherwise. Touchpad pinch gestures are delivered as Ctrl+wheel on Linux, so this also
        /// implements pinch-to-zoom.
        /// </summary>
        private void OnWindowPointerWheel(object? sender, PointerWheelEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            if (e.Delta.Y == 0) return;

            var inventoryHost = this.FindControl<LayoutTransformControl>("InventoryZoomHost");
            bool overInventory = false;
            if (inventoryHost != null)
            {
                // Use real hit testing: a hidden inventory tab still has bounds and would otherwise
                // capture wheel events meant for the map.
                for (var visual = this.InputHitTest(e.GetPosition(this)) as Visual; visual != null; visual = visual.GetVisualParent())
                {
                    if (visual == inventoryHost)
                    {
                        overInventory = true;
                        break;
                    }

                    if (visual is Window)
                    {
                        break;
                    }
                }
            }

            e.Handled = true;

            // Continuous zoom: scale by the actual wheel delta, so a touchpad pinch (small deltas)
            // zooms smoothly instead of jumping a fixed 20% per event.
            // 1.5x per full mouse notch (120 units) => a touchpad gesture of ~15 units gives ~5%.
            double factor = Math.Clamp(Math.Pow(1.5, e.Delta.Y / 120.0), 0.77, 1.3);
            if (overInventory)
            {
                vm.ZoomInventoryBy(factor);
            }
            else
            {
                vm.ZoomMapBy(factor);
            }
        }

        /// <summary>
        /// Pinch gesture handler for the whole window: over the inventory it scales the inventory,
        /// over the map it zooms the map. This is the touchpad/touchscreen zoom path; Ctrl+wheel is
        /// handled separately as a fallback for platforms which report pinch as a wheel event.
        /// </summary>
        private void OnWindowPinch(object? sender, PinchEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (e.Scale <= 0) return;

            double ratio = e.Scale / _lastPinchScale;
            _lastPinchScale = e.Scale;
            if (Math.Abs(ratio - 1.0) < 0.001) return;

            e.Handled = true;

            var inventoryHost = this.FindControl<LayoutTransformControl>("InventoryZoomHost");
            bool overInventory = false;
            for (var visual = e.Source as Visual; visual != null; visual = visual.GetVisualParent())
            {
                if (visual == inventoryHost)
                {
                    overInventory = true;
                    break;
                }

                if (visual is Window)
                {
                    break;
                }
            }

            if (overInventory)
            {
                vm.ZoomInventoryBy(ratio);
                _logger?.LogInformation("PINCH inventory x{Ratio:F3} -> {Scale:F2}", ratio, vm.InventoryScale);
            }
            else
            {
                vm.ZoomMapBy(ratio);
                _logger?.LogInformation("PINCH map x{Ratio:F3} -> {Scale:F2}", ratio, vm.MapScale);
            }
        }

        /// <summary>
        /// Handles a click on the map: converts it to a tile and asks the ViewModel to walk/attack there.
        /// </summary>
        private void OnMapPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not Control mapRoot) return;

            var point = e.GetPosition(mapRoot);
            bool rightClick = e.GetCurrentPoint(mapRoot).Properties.IsRightButtonPressed;
            if (!TryGetMapTile(mapRoot, point, out int tileX, out int tileY))
            {
                return;
            }

            var row = vm.FindScopeItemAt(tileX, tileY);
            Console.WriteLine($"[MAPCLICK] tile=({tileX},{tileY}) eraser={vm.EraserMode} row={(row == null ? "none" : row.Kind + ":" + row.Name)}");

            if (rightClick)
            {
                e.Handled = true;
                ShowMapTileMenu(vm, tileX, tileY, mapRoot, point);
                return;
            }

            if (vm.EraserMode)
            {
                // Eraser: remove the learned detection so the walker detects it again.
                e.Handled = true;
                _erasedThisDrag.Clear();
                _erasedThisDrag.Add((tileX, tileY));
                _ = vm.SendCommandAsync($"unblock {tileX} {tileY}");
                return;
            }

            if (row == null)
            {
                // Empty tile: walk directly (the menu is only for actionable objects).
                _ = vm.SendCommandAsync($"walkto {tileX} {tileY}");
                return;
            }

            ShowScopeMenu(vm, row, mapRoot, point);
        }

        /// <summary>Converts a point in the map root into a server tile (X right, Y upwards).</summary>
        private bool TryGetMapTile(Control mapRoot, Point point, out int tileX, out int tileY)
        {
            tileX = 0;
            tileY = 0;

            var mapImage = this.FindControl<Image>("MapBaseImage");
            if (mapImage == null || mapImage.Bounds.Width <= 1 || mapImage.Bounds.Height <= 1) return false;

            var origin = mapImage.TranslatePoint(new Point(0, 0), mapRoot) ?? new Point(0, 0);
            double relX = (point.X - origin.X) / mapImage.Bounds.Width;
            double relY = (point.Y - origin.Y) / mapImage.Bounds.Height;
            if (relX < 0 || relX > 1 || relY < 0 || relY > 1) return false;

            tileX = Math.Clamp((int)Math.Floor(relX * 256), 0, 255);
            // Higher screen rows are lower game Y: the server's Y grows upwards.
            tileY = Math.Clamp(255 - (int)Math.Floor(relY * 256), 0, 255);
            return true;
        }

        private void OnMapPointerMoved(object? sender, PointerEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm || !vm.EraserMode) return;
            if (sender is not Control mapRoot) return;
            if (!e.GetCurrentPoint(mapRoot).Properties.IsLeftButtonPressed) return;

            if (!TryGetMapTile(mapRoot, e.GetPosition(mapRoot), out int tileX, out int tileY)) return;
            if (!_erasedThisDrag.Add((tileX, tileY))) return;

            _ = vm.SendCommandAsync($"unblock {tileX} {tileY}");
        }

        private void OnMapPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            _erasedThisDrag.Clear();
        }

        /// <summary>
        /// Handles PropertyChanged events for the log ScrollViewer, primarily to detect manual scrolling.
        /// </summary>
        private void LogScrollViewer_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            // Check if the changed property is the scroll Offset
            if (e.Property == ScrollViewer.OffsetProperty && sender is ScrollViewer scrollViewer)
            {
                var extent = scrollViewer.Extent; // Total scrollable content size
                var offset = scrollViewer.Offset; // Current scroll position
                var viewport = scrollViewer.Viewport; // Visible area size

                // Determine if the ScrollViewer is scrollable
                bool canScroll = extent.Height > viewport.Height;

                if (canScroll)
                {
                    // Check if the user has scrolled away from the bottom (more than a small margin)
                    if (offset.Y < extent.Height - viewport.Height - 5) // Use a small margin for floating point comparisons
                    {
                        if (!_isUserScrolling)
                        {
                            _isUserScrolling = true;
                            // If auto-scroll was enabled, disable it
                            if (DataContext is MainWindowViewModel vm && vm.IsAutoScrollEnabled)
                            {
                                vm.IsAutoScrollEnabled = false;
                                _logger?.LogTrace("AutoScroll disabled due to manual scroll up.");
                            }
                        }
                    }
                    // Check if the user has scrolled back to or near the bottom
                    else if (offset.Y >= extent.Height - viewport.Height - 5)
                    {
                        if (_isUserScrolling)
                        {
                            _logger?.LogTrace("User scrolled to bottom, auto-scroll can be re-enabled.");
                            _isUserScrolling = false; // Reset flag
                        }
                        // If auto-scroll is enabled and we are at the bottom, ensure the flag is false
                        if (DataContext is MainWindowViewModel vm && vm.IsAutoScrollEnabled)
                        {
                            _isUserScrolling = false;
                        }
                    }
                }
                else // Not scrollable, reset flag
                {
                    _isUserScrolling = false;
                }
            }
        }

        private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                this.BeginMoveDrag(e);
                _logger?.LogTrace("Window move drag started.");
            }
        }

        /// <summary>
        /// Manually triggers the ClientSize PropertyChanged logic to recalculate map scale.
        /// Useful for initial setup after layout is complete.
        /// </summary>
        private void SimulateClientSizeChanged()
        {
            // Trigger the PropertyChanged handler specifically for ClientSize
            this.OnPropertyChanged(new AvaloniaPropertyChangedEventArgs<Size>(this, ClientSizeProperty, default, this.ClientSize, Avalonia.Data.BindingPriority.Style));
        }

        /// <summary>
        /// Handles changes in the DataContext, primarily to subscribe/unsubscribe from ViewModel events.
        /// </summary>
        private void MainWindow_DataContextChanged(object? sender, EventArgs e)
        {
            // Unsubscribe from the event of the old ViewModel
            if (this.DataContext is MainWindowViewModel oldVm)
            {
                oldVm.ScrollToLogEndRequested -= ViewModel_ScrollToLogEndRequested;
                oldVm.MapCenterRequested -= ViewModel_MapCenterRequested;
                oldVm.MapPanRequested -= ViewModel_MapPanRequested;
                oldVm.PropertyChanged -= ViewModel_PropertyChanged;
            }

            // Subscribe to the event of the new ViewModel
            if (this.DataContext is MainWindowViewModel newVm)
            {
                newVm.ScrollToLogEndRequested += ViewModel_ScrollToLogEndRequested;
                newVm.MapCenterRequested += ViewModel_MapCenterRequested;
                newVm.MapPanRequested += ViewModel_MapPanRequested;
                newVm.PropertyChanged += ViewModel_PropertyChanged;
                _lastMapScale = newVm.MapScale;

                // Trigger a scale calculation when the DataContext changes
                Dispatcher.UIThread.InvokeAsync(SimulateClientSizeChanged, DispatcherPriority.Background);
            }
        }

        /// <summary>
        /// Handles the ScrollToLogEndRequested event from the ViewModel to scroll the log to the end.
        /// Only scrolls if auto-scroll is enabled and the user hasn't manually scrolled up.
        /// </summary>
        private void ViewModel_ScrollToLogEndRequested(object? sender, EventArgs e)
        {
            // Ensure scrolling happens on the UI thread
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Scroll only if the ScrollViewer exists, auto-scroll is enabled in the VM, and the user is not manually scrolling
                if (_logScrollViewer != null && (sender as MainWindowViewModel)?.IsAutoScrollEnabled == true && !_isUserScrolling)
                {
                    _logScrollViewer.ScrollToEnd();
                    // The _isUserScrolling flag is managed by the ScrollViewer_PropertyChanged handler
                }
                else
                {
                    _logger?.LogTrace("AutoScroll requested but suppressed (ScrollViewer null, AutoScroll off, or user scrolling).");
                }
            });
        }

        /// <summary>
        /// Sets the logger instance for this window.
        /// </summary>
        /// <param name="logger">The logger instance.</param>
        public void SetLogger(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Handles the KeyDown event for the input TextBox to send the command on Enter key press.
        /// </summary>
        private void InputTextBox_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                // Check if DataContext is the ViewModel and the SendInputCommand can be executed
                if (DataContext is MainWindowViewModel viewModel && viewModel.SendInputCommand.CanExecute(viewModel.InputText))
                {
                    // Execute the command with the current text in the TextBox
                    viewModel.SendInputCommand.Execute(viewModel.InputText);
                    // The ViewModel is responsible for clearing InputText if needed
                }
                e.Handled = true; // Mark the event as handled to prevent other controls from processing it
            }
        }

        private void ChatTextBox_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (DataContext is MainWindowViewModel viewModel)
                {
                    viewModel.SendChatCommand.Execute(null);
                }

                e.Handled = true;
            }
        }
    }
}