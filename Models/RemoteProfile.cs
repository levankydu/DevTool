using CommunityToolkit.Mvvm.ComponentModel;
using Newtonsoft.Json;
using PathwayDevTool.Infrastructure;

namespace PathwayDevTool.Models
{
    /// <summary>Saved remote-access connection. <see cref="Password"/> always holds the
    /// stored (encrypted) form; the UI binds the <see cref="PasswordPlain"/> passthrough.</summary>
    public partial class RemoteProfile : ObservableObject
    {
        [ObservableProperty]
        private string? name;

        /// <summary>"Windows" or "Linux".</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsWindowsProfile))]
        [NotifyPropertyChangedFor(nameof(IsLinuxProfile))]
        [NotifyPropertyChangedFor(nameof(DefaultPort))]
        private string osType = "Windows";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HostPortText))]
        private string? host;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HostPortText))]
        private int port;

        [ObservableProperty]
        private string? userName;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(PasswordPlain))]
        [NotifyPropertyChangedFor(nameof(HasPassword))]
        [NotifyPropertyChangedFor(nameof(PasswordStatusText))]
        private string password = "";

        [ObservableProperty]
        private string? pemPath;

        [ObservableProperty]
        private bool useBuiltinRdp = true;

        [ObservableProperty]
        private string? rdpClientPath;

        [ObservableProperty]
        private string? rdpClientArgs;

        [JsonIgnore]
        public bool IsWindowsProfile => OsType == "Windows";

        [JsonIgnore]
        public bool IsLinuxProfile => !IsWindowsProfile;

        [JsonIgnore]
        public string HostPortText => string.IsNullOrWhiteSpace(Host) ? "" : (Port > 0 ? $"{Host}:{Port}" : Host);

        [JsonIgnore]
        public int DefaultPort => IsWindowsProfile ? 3389 : 22;

        [JsonIgnore]
        public string PasswordPlain
        {
            get => SecretProtector.Unprotect(Password);
            set => Password = SecretProtector.Protect(value ?? "");
        }

        [JsonIgnore]
        public bool HasPassword => !string.IsNullOrEmpty(SecretProtector.Unprotect(Password));

        [JsonIgnore]
        public string PasswordStatusText => HasPassword ? "Password saved" : "No password";

        // Switching OS resets the port only while it still holds a protocol default.
        partial void OnOsTypeChanged(string value)
        {
            if (Port is 0 or 22 or 3389)
                Port = DefaultPort;
        }

        public void CopyFrom(RemoteProfile other)
        {
            Name = other.Name;
            OsType = other.OsType;
            Host = other.Host;
            Port = other.Port;
            Password = other.Password;
            PemPath = other.PemPath;
            UseBuiltinRdp = other.UseBuiltinRdp;
            RdpClientPath = other.RdpClientPath;
            RdpClientArgs = other.RdpClientArgs;
            UserName = other.UserName;
        }

        public RemoteProfile Clone()
        {
            var clone = new RemoteProfile();
            clone.CopyFrom(this);
            return clone;
        }
    }
}
