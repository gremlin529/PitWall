using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace TrackTelemetryViewer;

public partial class SettingsWindow : Window
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    private readonly ObservableCollection<VehicleAliasSetting> _aliases;
    private readonly ObservableCollection<TrackAliasSetting> _trackAliases;
    private readonly ObservableCollection<string> _vehicleChoices;
    private readonly ObservableCollection<VehicleVisibilitySetting> _vehicles;
    private readonly ObservableCollection<ChartChannelSetting> _channels;
    private readonly HashSet<string> _catalogVehicleNames;
    private readonly HashSet<string> _customVehicleNames;
    private readonly HashSet<string> _hiddenVehicleNames;

    internal SettingsWindow(
        ViewerSettings settings,
        IEnumerable<string> aliases,
        IEnumerable<TrackAliasSetting> trackAliases,
        IEnumerable<string> vehicleNames,
        IEnumerable<string> catalogVehicleNames,
        IEnumerable<ChartChannelSetting> channels,
        IEnumerable<DriverAliasSetting> driverAliases,
        IEnumerable<string> driverNames)
    {
        InitializeComponent();
        _driverAliases = new ObservableCollection<DriverAliasSetting>(driverAliases);
        DriverNames = new ObservableCollection<string>(driverNames
            .Concat(_driverAliases.Select(alias => alias.DetectedName))
            .Concat(_driverAliases.Select(alias => alias.Name))
            .Where(name => !string.IsNullOrWhiteSpace(name) &&
                           !name.Equals(DriverSources.UnknownDriver, StringComparison.OrdinalIgnoreCase))
            .Select(name => name.Trim())
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase));
        DriverAliasList.ItemsSource = _driverAliases;
        _customVehicleNames = new HashSet<string>(settings.CustomVehicleNames, StringComparer.CurrentCultureIgnoreCase);
        _hiddenVehicleNames = new HashSet<string>(settings.HiddenVehicleNames, StringComparer.CurrentCultureIgnoreCase);
        var allVehicleNames = vehicleNames
            .Concat(settings.CustomVehicleNames)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        _vehicleChoices = new ObservableCollection<string>(allVehicleNames
            .Where(name => !_hiddenVehicleNames.Contains(name)));
        _vehicles = new ObservableCollection<VehicleVisibilitySetting>(allVehicleNames
            .Select(name => new VehicleVisibilitySetting(name, _hiddenVehicleNames.Contains(name))));
        var channelList = channels.ToArray();
        static int PinnedRank(ChartChannelSetting channel) => channel.Name.Equals("Speed", StringComparison.OrdinalIgnoreCase)
            ? 0
            : channel.Name.Equals("Delta Time", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
        _channels = new ObservableCollection<ChartChannelSetting>(channelList
            .OrderBy(PinnedRank)
            .ThenBy(channel => PinnedRank(channel) < 2 ? 0 : channel.IsEnabled ? 1 : 2)
            // Keep the existing order for enabled channels so manual ordering remains useful.
            .ThenBy(channel => PinnedRank(channel) < 2 || channel.IsEnabled
                ? Array.IndexOf(channelList, channel)
                : 0)
            // Disabled channels start alphabetically the next time Settings is opened.
            .ThenBy(channel => PinnedRank(channel) < 2 || channel.IsEnabled
                ? string.Empty
                : channel.Name, StringComparer.CurrentCultureIgnoreCase));
        _catalogVehicleNames = new HashSet<string>(catalogVehicleNames, StringComparer.CurrentCultureIgnoreCase);
        _aliases = new ObservableCollection<VehicleAliasSetting>(aliases
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(alias => alias, StringComparer.OrdinalIgnoreCase)
            .Select(alias => new VehicleAliasSetting(
                alias,
                settings.VehicleMappings.TryGetValue(alias, out var mappedName) ? mappedName : string.Empty)));
        _trackAliases = new ObservableCollection<TrackAliasSetting>(trackAliases
            .OrderBy(alias => alias.Alias, StringComparer.CurrentCultureIgnoreCase));
        VehicleNames = _vehicleChoices;
        DataContext = this;
        AliasList.ItemsSource = _aliases;
        TrackAliasList.ItemsSource = _trackAliases;
        VehicleNameList.ItemsSource = _vehicles;
        ChannelList.ItemsSource = _channels;
        DistanceUnitCombo.SelectedIndex = settings.DistanceUnits.Equals("Imperial", StringComparison.OrdinalIgnoreCase)
            ? 1
            : 0;
        LoggerCacheCheckBox.IsChecked = LoggerSessionCache.IsEnabled;
        Settings = settings;
    }

    /// <summary>Whether decoded logger files should be cached. The caller applies it, as it isn't a viewer setting.</summary>
    internal bool UseLoggerCache => LoggerCacheCheckBox.IsChecked == true;

    internal static string FormatCacheSize(long bytes) => bytes < 1024 * 1024
        ? "less than 1 MB"
        : $"{bytes / (1024d * 1024):N0} MB";

    // Filled in on hover, so the size is current.
    private void LoggerCacheCheckBox_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        var size = LoggerSessionCache.SizeBytes();
        LoggerCacheToolTipText.Text =
            "Saves a decoded copy of each AiM, VBOX and RaceBox file on this computer, so folders open much faster " +
            "after the first time. Your original files are never changed." +
            Environment.NewLine + Environment.NewLine +
            (size > 0 ? $"Currently using {FormatCacheSize(size)} of disk space." : "Currently using no disk space.") +
            Environment.NewLine + Environment.NewLine +
            "Unchecking this and saving deletes the saved copies. Checking it again rebuilds them the next time a " +
            "folder is opened.";
    }

    public ObservableCollection<string> VehicleNames { get; }

    public ObservableCollection<string> DriverNames { get; }

    private readonly ObservableCollection<DriverAliasSetting> _driverAliases;

    internal ViewerSettings Settings { get; private set; }
    internal IReadOnlyDictionary<string, string> VehicleRenames { get; private set; } =
        new Dictionary<string, string>(StringComparer.CurrentCultureIgnoreCase);

    private void AddVehicle_Click(object sender, RoutedEventArgs e)
    {
        var name = NewVehicleNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(this, "Enter a name for the new vehicle.",
                "Vehicle name required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var existingName = _vehicles.FirstOrDefault(vehicle =>
            vehicle.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (existingName is not null)
        {
            existingName.IsHidden = false;
            _hiddenVehicleNames.Remove(existingName.Name);
            if (!_vehicleChoices.Contains(existingName.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                AddVehicleChoice(existingName.Name);
            }

            VehicleNameList.Items.Refresh();
            NewVehicleNameBox.Clear();
            return;
        }

        var duplicateChoice = _vehicleChoices.FirstOrDefault(vehicleName =>
            vehicleName.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (duplicateChoice is not null)
        {
            MessageBox.Show(this, "That vehicle name is already available.",
                "Vehicle already exists", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        AddVehicleChoice(name);
        _vehicles.Add(new VehicleVisibilitySetting(name, false));
        _customVehicleNames.Add(name);
        NewVehicleNameBox.Clear();
    }

    private void ToggleVehicleVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: VehicleVisibilitySetting vehicle })
        {
            return;
        }

        vehicle.IsHidden = !vehicle.IsHidden;
        if (vehicle.IsHidden)
        {
            _hiddenVehicleNames.Add(vehicle.Name);
            _vehicleChoices.Remove(vehicle.Name);
        }
        else
        {
            _hiddenVehicleNames.Remove(vehicle.Name);
            if (!_vehicleChoices.Contains(vehicle.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                AddVehicleChoice(vehicle.Name);
            }
        }

    }

    private void AddVehicleChoice(string name)
    {
        var index = 0;
        while (index < _vehicleChoices.Count &&
               StringComparer.CurrentCultureIgnoreCase.Compare(_vehicleChoices[index], name) < 0)
        {
            index++;
        }

        _vehicleChoices.Insert(index, name);
    }

    private void ChannelFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var filter = ChannelFilterBox.Text;
        CollectionViewSource.GetDefaultView(_channels).Filter = string.IsNullOrWhiteSpace(filter)
            ? null
            : item => item is ChartChannelSetting channel && channel.MatchesFilter(filter);
    }

    private void MoveChannelUp_Click(object sender, RoutedEventArgs e) =>
        MoveChannel(sender, -1);

    private void MoveChannelDown_Click(object sender, RoutedEventArgs e) =>
        MoveChannel(sender, 1);

    private void MoveChannel(object sender, int offset)
    {
        if (sender is not FrameworkElement { Tag: ChartChannelSetting channel })
        {
            return;
        }

        var index = _channels.IndexOf(channel);
        // While filtered, step past hidden channels so the row swaps with its visible neighbour.
        var filter = ChannelFilterBox.Text;
        var targetIndex = index + offset;
        while (targetIndex >= 0 && targetIndex < _channels.Count && !_channels[targetIndex].MatchesFilter(filter))
        {
            targetIndex += offset;
        }

        if (index < 0 || targetIndex < 0 || targetIndex >= _channels.Count)
        {
            return;
        }

        _channels.Move(index, targetIndex);
        ChannelList.SelectedItem = channel;
        ChannelList.ScrollIntoView(channel);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (ChannelList.ItemContainerGenerator.ContainerFromItem(channel) is not ListBoxItem item)
            {
                return;
            }

            var arrow = offset < 0 ? "↑" : "↓";
            var button = FindChannelButton(item, channel, arrow);
            if (button is null || !button.IsVisible || button.ActualWidth <= 0 || button.ActualHeight <= 0)
            {
                return;
            }

            var screenPosition = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
            if (!SetCursorPos((int)Math.Round(screenPosition.X), (int)Math.Round(screenPosition.Y)))
            {
                MessageBox.Show(this,
                    new Win32Exception(Marshal.GetLastWin32Error()).Message,
                    "Could not move the pointer", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            button.Focus();
        });
    }

    private static Button? FindChannelButton(DependencyObject parent, ChartChannelSetting channel, string arrow)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is Button { Tag: ChartChannelSetting taggedChannel, Content: string content } button &&
                ReferenceEquals(taggedChannel, channel) && content == arrow)
            {
                return button;
            }

            var nested = FindChannelButton(child, channel, arrow);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var trackMappings = new Dictionary<string, string>(
            Settings.TrackMappings, StringComparer.OrdinalIgnoreCase);
        foreach (var alias in _trackAliases)
        {
            var name = alias.Name.Trim();
            if (string.IsNullOrWhiteSpace(name) ||
                name.Equals(alias.DefaultName, StringComparison.Ordinal))
            {
                trackMappings.Remove(alias.Key);
            }
            else
            {
                trackMappings[alias.Key] = name;
            }
        }

        var channelVisibility = new Dictionary<string, bool>(
            Settings.ChannelVisibility, StringComparer.OrdinalIgnoreCase);
        foreach (var channel in _channels)
        {
            channelVisibility[channel.Key] = channel.IsEnabled;
        }

        var renames = _vehicles.Where(vehicle => !string.IsNullOrWhiteSpace(vehicle.Name) &&
                !vehicle.Name.Equals(vehicle.OriginalName, StringComparison.CurrentCultureIgnoreCase))
            .ToDictionary(vehicle => vehicle.OriginalName, vehicle => vehicle.Name.Trim(),
                StringComparer.CurrentCultureIgnoreCase);
        VehicleRenames = renames;
        foreach (var (oldName, newName) in renames)
        {
            for (var index = 0; index < _aliases.Count; index++)
            {
                if (_aliases[index].VehicleName.Equals(oldName, StringComparison.CurrentCultureIgnoreCase))
                {
                    _aliases[index].VehicleName = newName;
                }
            }
            _customVehicleNames.Remove(oldName);
            _hiddenVehicleNames.Remove(oldName);
        }
        foreach (var vehicle in _vehicles)
        {
            vehicle.Name = vehicle.Name.Trim();
        }
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alias in _aliases)
        {
            var vehicleName = alias.VehicleName.Trim();
            if (!string.IsNullOrWhiteSpace(vehicleName))
            {
                mappings[alias.Alias] = vehicleName;
            }
        }
        var sessionVehicleMappings = new Dictionary<string, string>(
            Settings.SessionVehicleMappings, StringComparer.OrdinalIgnoreCase);
        foreach (var sessionGuid in sessionVehicleMappings.Keys.ToArray())
        {
            var mappedName = sessionVehicleMappings[sessionGuid];
            var renamed = renames.FirstOrDefault(pair =>
                pair.Key.Equals(mappedName, StringComparison.CurrentCultureIgnoreCase));
            if (!string.IsNullOrEmpty(renamed.Key))
            {
                sessionVehicleMappings[sessionGuid] = renamed.Value;
            }
        }

        var driverMappings = new Dictionary<string, string>(
            Settings.DriverMappings, StringComparer.OrdinalIgnoreCase);
        foreach (var driver in _driverAliases)
        {
            var name = driver.Name.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Equals(driver.DetectedName, StringComparison.Ordinal))
            {
                driverMappings.Remove(driver.Key);
            }
            else
            {
                driverMappings[driver.Key] = name;
            }
        }

        Settings = new ViewerSettings
        {
            DriverMappings = driverMappings,
            DistanceUnits = DistanceUnitCombo.SelectedIndex == 1 ? "Imperial" : "Metric",
            CustomVehicleNames = _customVehicleNames
                .Concat(renames.Values.Where(name => !_catalogVehicleNames.Contains(name)))
                .Where(name => !_catalogVehicleNames.Contains(name))
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToList(),
            HiddenVehicleNames = _hiddenVehicleNames
                .Concat(_vehicles.Where(vehicle => vehicle.IsHidden).Select(vehicle => vehicle.Name))
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToList(),
            VehicleMappings = mappings,
            SessionVehicleMappings = sessionVehicleMappings,
            ChannelVisibility = channelVisibility,
            ChannelOrder = _channels.Select(channel => channel.Key).ToList(),
            TrackMappings = trackMappings,
            SessionLayoutAssignments = new Dictionary<string, string>(
                Settings.SessionLayoutAssignments, StringComparer.OrdinalIgnoreCase),
            SessionTrackAssignments = new Dictionary<string, string>(
                Settings.SessionTrackAssignments, StringComparer.OrdinalIgnoreCase),
            ChartHeights = new Dictionary<string, double>(
                Settings.ChartHeights, StringComparer.OrdinalIgnoreCase)
        };
        DialogResult = true;
    }
}
