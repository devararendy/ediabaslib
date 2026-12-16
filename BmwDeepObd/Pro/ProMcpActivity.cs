using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.AppCompat.Widget;
using BmwDeepObd.Mcp;

namespace BmwDeepObd.Pro
{
    /// <summary>
    /// Settings and state of the MCP server that lets an AI assistant (Claude Code, ...) use the diagnostic functions.
    /// </summary>
    [Android.App.Activity(Label = "@string/pro_mcp_title",
        Name = ActivityCommon.AppNameSpace + "." + nameof(ProMcpActivity),
        LaunchMode = Android.Content.PM.LaunchMode.SingleTop,
        WindowSoftInputMode = SoftInput.StateAlwaysHidden,
        ConfigurationChanges = ActivityConfigChanges)]
    public class ProMcpActivity : BaseActivity
    {
        private const int MaxLogLines = 20;

        private McpConfig _config;
        private TextView _textStatus;
        private SwitchCompat _switchEnabled;
        private SwitchCompat _switchNetwork;
        private SwitchCompat _switchWrites;
        private EditText _editPort;
        private TextView _textAddresses;
        private TextView _textToken;
        private TextView _textCommand;
        private TextView _textLog;
        private TextView _textBattery;
        private bool _updating;
        private string _copyCommand;

        public override void ShowActionBar(bool show = true)
        {
            // the Pro screens use their own header
            base.ShowActionBar(false);
        }

        protected override void OnCreate(Bundle savedInstanceState)
        {
            SetTheme();
            base.OnCreate(savedInstanceState);
            _allowTitleHiding = false;
            ShowActionBar(false);
            SetContentView(Resource.Layout.pro_mcp);
            ProCommon.SetupHeader(this, GetString(Resource.String.pro_mcp_title), GetString(Resource.String.pro_mcp_subtitle));

            _config = McpConfig.Load(this);
            _textStatus = FindViewById<TextView>(Resource.Id.mcpStatus);
            _switchEnabled = FindViewById<SwitchCompat>(Resource.Id.mcpEnabled);
            _switchNetwork = FindViewById<SwitchCompat>(Resource.Id.mcpNetwork);
            _switchWrites = FindViewById<SwitchCompat>(Resource.Id.mcpWrites);
            _editPort = FindViewById<EditText>(Resource.Id.mcpPort);
            _textAddresses = FindViewById<TextView>(Resource.Id.mcpAddresses);
            _textToken = FindViewById<TextView>(Resource.Id.mcpToken);
            _textCommand = FindViewById<TextView>(Resource.Id.mcpCommand);
            _textLog = FindViewById<TextView>(Resource.Id.mcpLog);
            _textBattery = FindViewById<TextView>(Resource.Id.mcpBattery);
            FindViewById<Button>(Resource.Id.mcpBatterySettings).Click += (sender, args) => OpenBatterySettings();

            _switchEnabled.CheckedChange += (sender, args) =>
            {
                if (_updating)
                {
                    return;
                }

                _config.Enabled = args.IsChecked;
                _config.Save(this);
                if (_config.Enabled)
                {
                    McpService.Start(this);
                }
                else
                {
                    McpService.Stop(this);
                }

                UpdateDisplay();
            };

            _switchNetwork.CheckedChange += (sender, args) =>
            {
                if (_updating)
                {
                    return;
                }

                _config.AllowNetwork = args.IsChecked;
                SaveAndRestart();
            };

            _switchWrites.CheckedChange += (sender, args) =>
            {
                if (_updating)
                {
                    return;
                }

                if (args.IsChecked)
                {
                    new AlertDialog.Builder(this)
                        .SetTitle(Resource.String.pro_mcp_writes)
                        .SetMessage(Resource.String.pro_mcp_writes_question)
                        .SetPositiveButton(Resource.String.pro_mcp_writes_allow, (s, a) =>
                        {
                            _config.AllowWrites = true;
                            SaveAndRestart();
                        })
                        .SetNegativeButton(Resource.String.button_abort, (s, a) => UpdateDisplay())
                        .SetOnCancelListener(new CancelListener(UpdateDisplay))
                        .Show();
                    return;
                }

                _config.AllowWrites = false;
                SaveAndRestart();
            };

            _editPort.EditorAction += (sender, args) =>
            {
                if (args.ActionId == ImeAction.Done)
                {
                    ApplyPort();
                    HideKeyboard();
                }

                args.Handled = false;
            };
            _editPort.FocusChange += (sender, args) =>
            {
                if (!args.HasFocus)
                {
                    ApplyPort();
                }
            };

            FindViewById<Button>(Resource.Id.mcpTokenCopy).Click += (sender, args) => CopyText(_config.Token);
            FindViewById<Button>(Resource.Id.mcpCommandCopy).Click += (sender, args) => CopyText(_copyCommand);
            FindViewById<Button>(Resource.Id.mcpTokenNew).Click += (sender, args) =>
            {
                new AlertDialog.Builder(this)
                    .SetTitle(Resource.String.pro_mcp_token_new)
                    .SetMessage(Resource.String.pro_mcp_token_new_question)
                    .SetPositiveButton(Resource.String.pro_mcp_token_new, (s, a) =>
                    {
                        _config.Token = McpConfig.NewToken();
                        SaveAndRestart();
                    })
                    .SetNegativeButton(Resource.String.button_abort, (s, a) => { })
                    .Show();
            };

            McpServer.StateChanged += OnServerStateChanged;
            UpdateDisplay();
        }

        protected override void OnResume()
        {
            base.OnResume();
            ShowActionBar(false);
            UpdateDisplay();
        }

        protected override void OnDestroy()
        {
            McpServer.StateChanged -= OnServerStateChanged;
            base.OnDestroy();
        }

        private void OnServerStateChanged()
        {
            RunOnUiThread(() =>
            {
                if (!_activityDestroyed)
                {
                    UpdateDisplay();
                }
            });
        }

        private sealed class CancelListener : Java.Lang.Object, Android.Content.IDialogInterfaceOnCancelListener
        {
            private readonly Action _action;

            public CancelListener(Action action)
            {
                _action = action;
            }

            public void OnCancel(IDialogInterface dialog)
            {
                _action?.Invoke();
            }
        }

        private void HideKeyboard()
        {
            try
            {
                InputMethodManager imm = GetSystemService(InputMethodService) as InputMethodManager;
                imm?.HideSoftInputFromWindow(_editPort.WindowToken, HideSoftInputFlags.None);
                _editPort.ClearFocus();
            }
            catch (Exception)
            {
                // ignored
            }
        }

        private void ApplyPort()
        {
            if (!int.TryParse(_editPort.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) || port < 1024 || port > 65535)
            {
                Toast.MakeText(this, Resource.String.pro_mcp_port_invalid, ToastLength.Short)?.Show();
                UpdateDisplay();
                return;
            }

            if (port == _config.Port)
            {
                return;
            }

            _config.Port = port;
            SaveAndRestart();
        }

        private void SaveAndRestart()
        {
            _config.Save(this);
            if (_config.Enabled)
            {
                McpService.Start(this);
            }

            UpdateDisplay();
        }

        private void CopyText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            try
            {
                ClipboardManager clipboard = GetSystemService(ClipboardService) as ClipboardManager;
                if (clipboard != null)
                {
                    clipboard.PrimaryClip = ClipData.NewPlainText("Deep OBD", text);
                }
                Toast.MakeText(this, Resource.String.pro_mcp_copied, ToastLength.Short)?.Show();
            }
            catch (Exception)
            {
                // ignored
            }
        }

        /// <summary>
        /// With a VPN that apps cannot bypass (e.g. Tailscale), Android drops connections from the local network to this app.
        /// </summary>
        private bool IsVpnActive()
        {
            try
            {
                if (GetSystemService(ConnectivityService) is not Android.Net.ConnectivityManager connectivityManager)
                {
                    return false;
                }

                Android.Net.NetworkCapabilities capabilities = connectivityManager.GetNetworkCapabilities(connectivityManager.ActiveNetwork);
                return capabilities != null && capabilities.HasTransport(Android.Net.TransportType.Vpn);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool IsBatteryUnrestricted()
        {
            try
            {
                return GetSystemService(PowerService) is Android.OS.PowerManager powerManager && powerManager.IsIgnoringBatteryOptimizations(PackageName);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void OpenBatterySettings()
        {
            try
            {
                // the app details hold the battery usage (Unrestricted / Optimized / Restricted)
                Intent intent = new Intent(Android.Provider.Settings.ActionApplicationDetailsSettings, Android.Net.Uri.Parse("package:" + PackageName));
                StartActivity(intent);
            }
            catch (Exception)
            {
                try
                {
                    StartActivity(new Intent(Android.Provider.Settings.ActionIgnoreBatteryOptimizationSettings));
                }
                catch (Exception)
                {
                    // ignored
                }
            }
        }

        private static string Command(string address, int port, string token)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "claude mcp add --transport http deep-obd http://{0}:{1}{2} --header \"Authorization: Bearer {3}\"",
                address, port, McpServer.EndpointPath, token);
        }

        private void UpdateDisplay()
        {
            _updating = true;
            try
            {
                bool running = McpServer.IsRunning;
                _switchEnabled.Checked = _config.Enabled;
                _switchNetwork.Checked = _config.AllowNetwork;
                _switchWrites.Checked = _config.AllowWrites;
                if (!_editPort.HasFocus)
                {
                    _editPort.Text = _config.Port.ToString(CultureInfo.InvariantCulture);
                }

                List<KeyValuePair<string, string>> addresses = _config.AllowNetwork ? McpServer.GetLocalAddresses() : new List<KeyValuePair<string, string>>();
                if (running)
                {
                    string text = string.Format(GetString(Resource.String.pro_mcp_status_running), McpService.AddressText(_config));
                    if (McpTools.CallActive)
                    {
                        text += " · " + GetString(Resource.String.pro_mcp_status_busy);
                    }

                    _textStatus.Text = text;
                    _textStatus.SetTextColor(ProCommon.GetColor(this, Resource.Color.pro_ok_text));
                }
                else if (_config.Enabled && !string.IsNullOrEmpty(McpServer.LastError))
                {
                    _textStatus.Text = string.Format(GetString(Resource.String.pro_mcp_status_error), McpServer.LastError);
                    _textStatus.SetTextColor(ProCommon.GetColor(this, Resource.Color.pro_danger_text));
                }
                else
                {
                    _textStatus.Text = GetString(Resource.String.pro_mcp_status_off);
                    _textStatus.SetTextColor(ProCommon.GetColor(this, Resource.Color.pro_muted));
                }

                StringBuilder sbAddresses = new StringBuilder();
                sbAddresses.Append(string.Format(CultureInfo.InvariantCulture, "{0,-8} 127.0.0.1", "local"));
                foreach (KeyValuePair<string, string> address in addresses)
                {
                    sbAddresses.Append('\n');
                    sbAddresses.Append(string.Format(CultureInfo.InvariantCulture, "{0,-8} {1}", address.Key, address.Value));
                }

                if (!_config.AllowNetwork)
                {
                    sbAddresses.Append('\n');
                    sbAddresses.Append(GetString(Resource.String.pro_mcp_local_only));
                }
                else if (IsVpnActive())
                {
                    sbAddresses.Append("\n\n");
                    sbAddresses.Append(GetString(Resource.String.pro_mcp_vpn_note));
                }

                _textAddresses.Text = sbAddresses.ToString();
                _textToken.Text = _config.Token;
                bool unrestricted = IsBatteryUnrestricted();
                _textBattery.Text = GetString(unrestricted ? Resource.String.pro_mcp_battery_ok : Resource.String.pro_mcp_battery_optimized);
                _textBattery.SetTextColor(ProCommon.GetColor(this, unrestricted ? Resource.Color.pro_ok_text : Resource.Color.pro_danger_text));

                StringBuilder sbCommand = new StringBuilder();
                sbCommand.Append(GetString(Resource.String.pro_mcp_client_local));
                sbCommand.Append('\n');
                sbCommand.Append(Command("127.0.0.1", _config.Port, _config.Token));
                _copyCommand = Command("127.0.0.1", _config.Port, _config.Token);
                if (addresses.Count > 0)
                {
                    sbCommand.Append("\n\n");
                    sbCommand.Append(GetString(Resource.String.pro_mcp_client_remote));
                    sbCommand.Append('\n');
                    sbCommand.Append(Command(addresses[0].Value, _config.Port, _config.Token));
                    _copyCommand = Command(addresses[0].Value, _config.Port, _config.Token);
                }

                _textCommand.Text = sbCommand.ToString();

                List<McpServer.LogEntry> log = McpServer.GetLog();
                StringBuilder sbLog = new StringBuilder();
                foreach (McpServer.LogEntry entry in Enumerable.Reverse(log).Take(MaxLogLines))
                {
                    if (sbLog.Length > 0)
                    {
                        sbLog.Append('\n');
                    }

                    sbLog.Append(entry.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                    if (!string.IsNullOrEmpty(entry.Client))
                    {
                        sbLog.Append(' ').Append(entry.Client);
                    }

                    sbLog.Append(entry.Error ? " ! " : "  ").Append(entry.Text);
                }

                _textLog.Text = sbLog.Length > 0 ? sbLog.ToString() : GetString(Resource.String.pro_mcp_log_empty);
            }
            finally
            {
                _updating = false;
            }
        }
    }
}
