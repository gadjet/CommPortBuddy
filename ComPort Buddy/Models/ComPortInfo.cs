using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ComPortBuddy.Models;

public enum PortCategory
{
    Usb,
    Bluetooth,
    System
}

public sealed class ComPortInfo : INotifyPropertyChanged
{
    private string _friendlyDescription = string.Empty;
    private string _rawFriendlyName = string.Empty;
    private string _nickname = string.Empty;
    private bool? _isBusy;
    private bool _isMonitoredBySelf;
    private bool _isNewlyConnected;
    private bool _justCopied;
    private bool _isEditingNickname;

    public required string PortName { get; init; }
    public int PortNumber { get; init; }
    public required string DeviceKey { get; init; }
    public string DeviceInstanceId { get; init; } = string.Empty;
    public string VidPid { get; init; } = string.Empty;
    public string? SerialNumber { get; init; }
    public string Manufacturer { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
    public PortCategory Category { get; init; }
    public DateTime ConnectedAt { get; init; } = DateTime.Now;

    public string FriendlyDescription
    {
        get => _friendlyDescription;
        set
        {
            if (SetField(ref _friendlyDescription, value))
            {
                OnPropertyChanged(nameof(PrimaryTitle));
                OnPropertyChanged(nameof(SecondarySubtitle));
                OnPropertyChanged(nameof(HasSecondarySubtitle));
            }
        }
    }

    public string RawFriendlyName
    {
        get => _rawFriendlyName;
        set
        {
            if (SetField(ref _rawFriendlyName, value))
                OnPropertyChanged(nameof(TooltipText));
        }
    }

    public string Nickname
    {
        get => _nickname;
        set
        {
            if (SetField(ref _nickname, value))
            {
                OnPropertyChanged(nameof(HasNickname));
                OnPropertyChanged(nameof(PrimaryTitle));
                OnPropertyChanged(nameof(SecondarySubtitle));
                OnPropertyChanged(nameof(HasSecondarySubtitle));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public bool HasNickname => !string.IsNullOrWhiteSpace(_nickname);

    public string PrimaryTitle => HasNickname ? _nickname.Trim() : FriendlyDescription;

    public string SecondarySubtitle
    {
        get
        {
            var parts = new List<string>();
            if (HasNickname && !string.IsNullOrWhiteSpace(FriendlyDescription))
                parts.Add(FriendlyDescription);
            else if (!string.IsNullOrWhiteSpace(VidPid))
                parts.Add(VidPid);

            if (!string.IsNullOrWhiteSpace(SerialNumber))
                parts.Add($"SN: {SerialNumber}");

            return string.Join("  •  ", parts);
        }
    }

    public bool HasSecondarySubtitle => !string.IsNullOrWhiteSpace(SecondarySubtitle);

    /// <summary>
    /// true = In Use by another app, false = Free/Available, null = Not probed (e.g., Bluetooth passive link).
    /// </summary>
    public bool? IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetField(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(StatusKind));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public bool IsMonitoredBySelf
    {
        get => _isMonitoredBySelf;
        set
        {
            if (SetField(ref _isMonitoredBySelf, value))
            {
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(StatusKind));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public string StatusLabel => _isMonitoredBySelf
        ? "MONITOR"
        : _isBusy switch
        {
            true => "IN USE",
            false => "READY",
            null => Category == PortCategory.Bluetooth ? "BT" : "IDLE"
        };

    public string StatusKind => _isMonitoredBySelf
        ? "Monitored"
        : _isBusy switch
        {
            true => "Busy",
            false => "Ready",
            null => "Neutral"
        };

    public bool IsNewlyConnected
    {
        get => _isNewlyConnected;
        set => SetField(ref _isNewlyConnected, value);
    }

    public bool JustCopied
    {
        get => _justCopied;
        set => SetField(ref _justCopied, value);
    }

    public bool IsEditingNickname
    {
        get => _isEditingNickname;
        set => SetField(ref _isEditingNickname, value);
    }

    public string TooltipText
    {
        get
        {
            var lines = new List<string>
            {
                $"{PortName} — {PrimaryTitle}"
            };
            if (!string.IsNullOrWhiteSpace(RawFriendlyName) && RawFriendlyName != PrimaryTitle)
                lines.Add($"Windows Name: {RawFriendlyName}");
            if (!string.IsNullOrWhiteSpace(VidPid))
                lines.Add($"USB VID:PID: {VidPid}");
            if (!string.IsNullOrWhiteSpace(SerialNumber))
                lines.Add($"Serial / MAC: {SerialNumber}");
            if (!string.IsNullOrWhiteSpace(Manufacturer) && !Manufacturer.StartsWith('('))
                lines.Add($"Manufacturer: {Manufacturer}");
            lines.Add($"Status: {(_isMonitoredBySelf ? "Viewing in ComPort Buddy Serial Monitor" : _isBusy == true ? "Busy / Opened by another application" : _isBusy == false ? "Available" : "Passive (not probed)")}");
            lines.Add("Left-click: Copy COM port  •  >_ : Open Smart Serial Monitor  •  ✎ : Set board nickname");
            return string.Join(Environment.NewLine, lines);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
