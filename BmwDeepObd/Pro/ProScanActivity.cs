using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using EdiabasLib;

namespace BmwDeepObd.Pro
{
    /// <summary>
    /// Reads the fault memory of all control units of the configured vehicle.
    /// </summary>
    [Android.App.Activity(Label = "@string/pro_scan_title",
        Name = ActivityCommon.AppNameSpace + "." + nameof(ProScanActivity),
        WindowSoftInputMode = SoftInput.StateAlwaysHidden,
        ConfigurationChanges = ActivityConfigChanges)]
    public class ProScanActivity : BaseActivity
    {
        private enum ModuleState
        {
            Pending,
            Reading,
            Ok,
            Faults,
            NoResponse,
        }

        private class FaultEntry
        {
            public string Code { get; set; }
            public string Text { get; set; }
            public string TextTranslated { get; set; }
            public string Present { get; set; }
        }

        private class ModuleEntry
        {
            public ModuleEntry(VehicleProfile.EcuEntry ecu)
            {
                Ecu = ecu;
            }

            public VehicleProfile.EcuEntry Ecu { get; }
            public ModuleState State { get; set; } = ModuleState.Pending;
            public string Message { get; set; }
            public List<FaultEntry> Faults { get; } = new List<FaultEntry>();
            public bool Expanded { get; set; }
        }

        private ProCommon.CommSettings _settings;
        private VehicleProfile _profile;
        private ActivityCommon _activityCommon;
        private ProSession _session;
        private readonly List<ModuleEntry> _modules = new List<ModuleEntry>();
        private volatile bool _stopRequested;
        private bool _running;
        private DateTime _scanTime;
        private TextView _textModules;
        private TextView _textFaults;
        private TextView _textOk;
        private TextView _textStatus;
        private ProgressBar _progress;
        private LinearLayout _list;
        private Button _primaryButton;
        private Button _secondaryButton;

        public override void ShowActionBar(bool show = true)
        {
            // the Pro screens use their own header
            base.ShowActionBar(false);
        }

        protected override void OnResume()
        {
            base.OnResume();
            ShowActionBar(false);
        }

        protected override void OnCreate(Bundle savedInstanceState)
        {
            SetTheme();
            base.OnCreate(savedInstanceState);
            _allowTitleHiding = false;
            ShowActionBar(false);
            SetContentView(Resource.Layout.pro_scan);

            _settings = ProCommon.CommSettings.FromIntent(Intent);
            _profile = string.IsNullOrEmpty(_settings.ConfigFile) ? null : VehicleProfile.Load(_settings.ConfigFile);
            _activityCommon = new ActivityCommon(this);
            _session = new ProSession(_activityCommon, _settings);

            ProCommon.SetupHeader(this, GetString(Resource.String.pro_scan_title), _profile?.Title);
            _textModules = FindViewById<TextView>(Resource.Id.proScanModules);
            _textFaults = FindViewById<TextView>(Resource.Id.proScanFaults);
            _textOk = FindViewById<TextView>(Resource.Id.proScanOk);
            _textStatus = FindViewById<TextView>(Resource.Id.proScanStatus);
            _progress = FindViewById<ProgressBar>(Resource.Id.proScanProgress);
            _list = FindViewById<LinearLayout>(Resource.Id.proScanList);
            _primaryButton = FindViewById<Button>(Resource.Id.proPrimaryButton);
            _secondaryButton = FindViewById<Button>(Resource.Id.proSecondaryButton);
            _primaryButton.Click += (sender, args) => PrimaryClicked();
            _secondaryButton.Click += (sender, args) => SaveReport();

            if (_profile != null)
            {
                foreach (VehicleProfile.EcuEntry ecu in _profile.EcuList)
                {
                    _modules.Add(new ModuleEntry(ecu));
                }
            }

            UpdateDisplay();
            if (_modules.Count > 0 && _session.IsInterfaceSelected)
            {
                StartScan();
            }
            else
            {
                _textStatus.Text = GetString(_modules.Count == 0 ? Resource.String.pro_unavail_no_vehicle : Resource.String.pro_comm_no_interface);
            }
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            _stopRequested = true;
            ProSession session = _session;
            _session = null;
            if (session != null)
            {
                session.Abort();
                new Thread(() => session.Dispose()).Start();
            }

            _activityCommon?.Dispose();
            _activityCommon = null;
        }

        public override void OnBackPressedEvent()
        {
            if (_running)
            {
                _stopRequested = true;
                _session?.Abort();
            }

            base.OnBackPressedEvent();
        }

        private int FaultCount => _modules.Sum(x => x.Faults.Count);
        private int FaultModuleCount => _modules.Count(x => x.Faults.Count > 0);
        private int OkCount => _modules.Count(x => x.State == ModuleState.Ok);

        private void PrimaryClicked()
        {
            if (_running)
            {
                _stopRequested = true;
                _session?.Abort();
                _primaryButton.Enabled = false;
                return;
            }

            if (FaultCount > 0)
            {
                new AlertDialog.Builder(this)
                    .SetTitle(Resource.String.pro_scan_clear)
                    .SetMessage(string.Format(GetString(Resource.String.pro_scan_clear_question), FaultCount, FaultModuleCount))
                    .SetPositiveButton(Resource.String.button_yes, (sender, args) => StartScan(true))
                    .SetNegativeButton(Resource.String.button_no, (sender, args) => { })
                    .Show();
                return;
            }

            StartScan();
        }

        private void StartScan(bool clearFaults = false)
        {
            if (_running || _session == null)
            {
                return;
            }

            List<ModuleEntry> clearList = clearFaults ? _modules.Where(x => x.Faults.Count > 0).ToList() : new List<ModuleEntry>();
            foreach (ModuleEntry module in _modules)
            {
                module.State = ModuleState.Pending;
                module.Message = null;
                module.Faults.Clear();
            }

            _running = true;
            _stopRequested = false;
            _scanTime = DateTime.Now;
            UpdateDisplay();

            ProSession session = _session;
            VehicleProfile profile = _profile;
            List<ModuleEntry> modules = _modules.ToList();
            Thread thread = new Thread(() =>
            {
                foreach (ModuleEntry module in clearList)
                {
                    if (_stopRequested)
                    {
                        break;
                    }

                    RunOnUiThread(() => _textStatus.Text = string.Format(GetString(Resource.String.pro_scan_clearing), module.Ecu.Name));
                    try
                    {
                        session.RunJob(module.Ecu.Sgbd, "FS_LOESCHEN", string.Empty);
                    }
                    catch (Exception)
                    {
                        // checked by the following scan
                    }
                }

                for (int i = 0; i < modules.Count && !_stopRequested; i++)
                {
                    ModuleEntry module = modules[i];
                    module.State = ModuleState.Reading;
                    RunOnUiThread(UpdateDisplay);

                    ReadModule(session, module);
                    RunOnUiThread(UpdateDisplay);
                }

                string voltage = null;
                string mileage = null;
                if (!_stopRequested)
                {
                    RunOnUiThread(() => _textStatus.Text = GetString(Resource.String.pro_scan_vehicle_data));
                    voltage = ProServiceRunActivity.ReadBatteryVoltage(session, profile);
                    mileage = ReadMileage(session, profile, modules);
                }

                RunOnUiThread(() =>
                {
                    if (_activityDestroyed)
                    {
                        return;
                    }

                    _running = false;
                    bool complete = modules.All(x => x.State != ModuleState.Pending && x.State != ModuleState.Reading);
                    if (complete)
                    {
                        string configFile = _settings.ConfigFile;
                        ProStore.SetString(this, configFile, ProStore.KeyScanTime, _scanTime.Ticks.ToString(CultureInfo.InvariantCulture));
                        ProStore.SetString(this, configFile, ProStore.KeyScanModules, modules.Count.ToString(CultureInfo.InvariantCulture));
                        ProStore.SetString(this, configFile, ProStore.KeyScanFaults, FaultCount.ToString(CultureInfo.InvariantCulture));
                        ProStore.SetString(this, configFile, ProStore.KeyScanFaultModules, FaultModuleCount.ToString(CultureInfo.InvariantCulture));
                        if (!string.IsNullOrEmpty(voltage))
                        {
                            ProStore.SetString(this, configFile, ProStore.KeyBattery, voltage);
                        }

                        if (!string.IsNullOrEmpty(mileage))
                        {
                            ProStore.SetString(this, configFile, ProStore.KeyMileage, mileage);
                        }
                    }

                    foreach (ModuleEntry module in modules)
                    {
                        if (module.State == ModuleState.Pending || module.State == ModuleState.Reading)
                        {
                            module.State = ModuleState.Pending;
                        }
                    }

                    UpdateDisplay();
                    TranslateFaults();
                });
            });
            thread.Start();
        }

        private void ReadModule(ProSession session, ModuleEntry module)
        {
            try
            {
                List<Dictionary<string, EdiabasNet.ResultData>> results = session.RunJob(module.Ecu.Sgbd, "FS_LESEN", string.Empty);
                if (!ProSession.IsJobOk(results))
                {
                    module.State = ModuleState.NoResponse;
                    module.Message = ProSession.JobStatus(results);
                    return;
                }

                foreach (Dictionary<string, EdiabasNet.ResultData> resultDict in results)
                {
                    long? code = ProSession.GetLong(resultDict, "F_ORT_NR");
                    if (code == null)
                    {
                        continue;
                    }

                    module.Faults.Add(new FaultEntry
                    {
                        Code = string.Format(CultureInfo.InvariantCulture, "{0:X04}", code.Value),
                        Text = ProSession.GetString(resultDict, "F_ORT_TEXT") ?? string.Empty,
                        Present = ProSession.GetString(resultDict, "F_VORHANDEN_TEXT"),
                    });
                }

                module.State = module.Faults.Count > 0 ? ModuleState.Faults : ModuleState.Ok;
            }
            catch (Exception ex)
            {
                module.State = ModuleState.NoResponse;
                module.Message = ProSession.ShortError(ex);
            }
        }

        private static string ReadMileage(ProSession session, VehicleProfile profile, List<ModuleEntry> modules)
        {
            try
            {
                VehicleProfile.EcuEntry kombi = profile?.FindByGroup("D_KOMBI") ?? profile?.FindByGroup("G_KOMBI");
                if (kombi == null || modules.Any(x => x.Ecu == kombi && x.State == ModuleState.NoResponse))
                {
                    return null;
                }

                string[] jobs = { "STATUS_KILOMETERSTAND", "KILOMETERSTAND_LESEN" };
                foreach (string job in jobs)
                {
                    if (!session.HasJob(kombi.Sgbd, job))
                    {
                        continue;
                    }

                    List<Dictionary<string, EdiabasNet.ResultData>> results = session.RunJob(kombi.Sgbd, job, string.Empty);
                    if (!ProSession.IsJobOk(results))
                    {
                        continue;
                    }

                    foreach (Dictionary<string, EdiabasNet.ResultData> resultDict in results)
                    {
                        foreach (string key in resultDict.Keys)
                        {
                            if (!key.Contains("KILOMETER", StringComparison.OrdinalIgnoreCase) && !key.EndsWith("_KM", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            double? value = ProSession.GetDouble(resultDict, key);
                            if (value.HasValue && value.Value > 0)
                            {
                                return string.Format(CultureInfo.InvariantCulture, "{0:#,0} km", value.Value).Replace(",", " ");
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // ignored
            }

            return null;
        }

        private void TranslateFaults()
        {
            if (_activityCommon == null || !ActivityCommon.EnableTranslation || !_activityCommon.IsTranslationRequired())
            {
                return;
            }

            List<FaultEntry> faults = _modules.SelectMany(x => x.Faults).Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToList();
            if (faults.Count == 0)
            {
                return;
            }

            List<string> texts = faults.Select(x => x.Text).ToList();
            _activityCommon.TranslateStrings(texts, transList =>
            {
                if (_activityDestroyed || transList == null || transList.Count != faults.Count)
                {
                    return;
                }

                for (int i = 0; i < faults.Count; i++)
                {
                    faults[i].TextTranslated = transList[i];
                }

                UpdateDisplay();
            });
        }

        private void UpdateDisplay()
        {
            if (_activityDestroyed)
            {
                return;
            }

            int done = _modules.Count(x => x.State != ModuleState.Pending && x.State != ModuleState.Reading);
            _textModules.Text = _modules.Count.ToString(CultureInfo.InvariantCulture);
            _textFaults.Text = FaultCount.ToString(CultureInfo.InvariantCulture);
            _textOk.Text = OkCount.ToString(CultureInfo.InvariantCulture);
            _progress.Max = Math.Max(1, _modules.Count);
            _progress.Progress = done;

            if (_running)
            {
                ModuleEntry reading = _modules.FirstOrDefault(x => x.State == ModuleState.Reading);
                if (reading != null)
                {
                    _textStatus.Text = string.Format(GetString(Resource.String.pro_scan_reading), reading.Ecu.Name, done + 1, _modules.Count);
                }

                _primaryButton.Text = GetString(Resource.String.pro_scan_stop);
                _primaryButton.Enabled = !_stopRequested;
                _secondaryButton.Enabled = false;
            }
            else
            {
                if (_modules.Count > 0 && done == _modules.Count)
                {
                    _textStatus.Text = string.Format(GetString(Resource.String.pro_scan_done), _scanTime.ToString("t", CultureInfo.CurrentCulture));
                }
                else if (done > 0)
                {
                    _textStatus.Text = GetString(Resource.String.pro_scan_stopped);
                }

                _primaryButton.Text = GetString(FaultCount > 0 ? Resource.String.pro_scan_clear : Resource.String.pro_scan_again);
                _primaryButton.Enabled = _modules.Count > 0;
                _secondaryButton.Enabled = done > 0;
            }

            BuildList();
        }

        private void BuildList()
        {
            _list.RemoveAllViews();
            IEnumerable<ModuleEntry> ordered = _modules
                .OrderBy(x => x.State == ModuleState.Faults ? 0 : x.State == ModuleState.NoResponse ? 1 : x.State == ModuleState.Reading ? 2 : x.State == ModuleState.Ok ? 4 : 3);
            foreach (ModuleEntry module in ordered)
            {
                View view = LayoutInflater.Inflate(Resource.Layout.pro_scan_module, _list, false);
                ImageView dot = view.FindViewById<ImageView>(Resource.Id.proModuleDot);
                TextView name = view.FindViewById<TextView>(Resource.Id.proModuleName);
                TextView sgbd = view.FindViewById<TextView>(Resource.Id.proModuleSgbd);
                TextView state = view.FindViewById<TextView>(Resource.Id.proModuleState);
                ImageView expand = view.FindViewById<ImageView>(Resource.Id.proModuleExpand);
                LinearLayout details = view.FindViewById<LinearLayout>(Resource.Id.proModuleDetails);

                name.Text = module.Ecu.Name;
                sgbd.Text = module.Ecu.Sgbd;

                int dotColor = Resource.Color.pro_faint;
                switch (module.State)
                {
                    case ModuleState.Reading:
                        dotColor = Resource.Color.pro_accent;
                        state.Text = GetString(Resource.String.pro_state_reading);
                        state.SetTextColor(ProCommon.GetColor(this, Resource.Color.pro_accent));
                        break;

                    case ModuleState.Ok:
                        dotColor = Resource.Color.pro_ok;
                        state.Text = GetString(Resource.String.pro_state_ok);
                        state.SetTextColor(ProCommon.GetColor(this, Resource.Color.pro_ok_text));
                        state.SetBackgroundResource(Resource.Drawable.pro_chip_ok_bg);
                        break;

                    case ModuleState.Faults:
                        dotColor = Resource.Color.pro_danger;
                        state.Text = string.Format(GetString(Resource.String.pro_state_faults), module.Faults.Count);
                        state.SetTextColor(ProCommon.GetColor(this, Resource.Color.pro_danger_text));
                        state.SetBackgroundResource(Resource.Drawable.pro_chip_danger_bg);
                        break;

                    case ModuleState.NoResponse:
                        dotColor = Resource.Color.pro_muted;
                        state.Text = GetString(Resource.String.pro_state_no_response);
                        state.SetTextColor(ProCommon.GetColor(this, Resource.Color.pro_muted));
                        break;

                    default:
                        state.Text = "—";
                        state.SetTextColor(ProCommon.GetColor(this, Resource.Color.pro_faint));
                        break;
                }

                dot.SetColorFilter(ProCommon.GetColor(this, dotColor));
                bool expandable = module.Faults.Count > 0 || !string.IsNullOrEmpty(module.Message);
                expand.Visibility = expandable ? ViewStates.Visible : ViewStates.Invisible;
                expand.Rotation = module.Expanded ? 180 : 0;
                if (expandable && module.Expanded)
                {
                    details.Visibility = ViewStates.Visible;
                    FillDetails(details, module);
                }

                view.FindViewById(Resource.Id.proModuleHeader).Click += (sender, args) =>
                {
                    if (!expandable)
                    {
                        return;
                    }

                    module.Expanded = !module.Expanded;
                    BuildList();
                };
                _list.AddView(view);
            }
        }

        private TextView Text(string text, int styleRes)
        {
            TextView textView = new TextView(this, null, 0, styleRes)
            {
                Text = text
            };
            textView.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            return textView;
        }

        private void FillDetails(LinearLayout details, ModuleEntry module)
        {
            if (!string.IsNullOrEmpty(module.Message))
            {
                details.AddView(Text(module.Message, Resource.Style.ProMuted));
            }

            foreach (FaultEntry fault in module.Faults)
            {
                LinearLayout box = new LinearLayout(this) { Orientation = Orientation.Vertical };
                box.SetBackgroundResource(Resource.Drawable.pro_card2_bg);
                int padding = ProCommon.Dp(this, 12);
                box.SetPadding(padding, padding, padding, padding);
                LinearLayout.LayoutParams boxParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
                boxParams.TopMargin = ProCommon.Dp(this, 8);
                box.LayoutParameters = boxParams;

                TextView code = Text(fault.Code + (string.IsNullOrEmpty(fault.Present) ? string.Empty : "  ·  " + fault.Present), Resource.Style.ProMono);
                code.SetTextColor(ProCommon.GetColor(this, Resource.Color.pro_danger_text));
                code.TextSize = 12;
                box.AddView(code);

                bool hasTranslation = !string.IsNullOrEmpty(fault.TextTranslated) && fault.TextTranslated != fault.Text;
                TextView text = Text(hasTranslation ? fault.TextTranslated : fault.Text, Resource.Style.ProText);
                ((LinearLayout.LayoutParams)text.LayoutParameters).TopMargin = ProCommon.Dp(this, 4);
                box.AddView(text);

                if (hasTranslation)
                {
                    TextView original = Text(fault.Text, Resource.Style.ProMuted);
                    original.SetTypeface(original.Typeface, Android.Graphics.TypefaceStyle.Italic);
                    box.AddView(original);
                    if (ActivityCommon.SelectedTranslator == ActivityCommon.TranslatorType.MlKitOnDevice)
                    {
                        TextView note = Text(GetString(Resource.String.pro_translated_on_device), Resource.Style.ProLabel);
                        ((LinearLayout.LayoutParams)note.LayoutParameters).TopMargin = ProCommon.Dp(this, 6);
                        box.AddView(note);
                    }
                }

                details.AddView(box);
            }
        }

        private void SaveReport()
        {
            string reportsDir = ProCommon.ReportsDir(_settings.AppDataDir);
            if (string.IsNullOrEmpty(reportsDir))
            {
                return;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Deep OBD module scan");
            sb.AppendLine(_scanTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            if (_profile != null)
            {
                sb.AppendLine(_profile.Title + (string.IsNullOrEmpty(_profile.SubTitle) ? string.Empty : " · " + _profile.SubTitle));
                if (!string.IsNullOrEmpty(_profile.Vin))
                {
                    sb.AppendLine("VIN " + _profile.Vin);
                }
            }

            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Modules {0} · Faults {1} · OK {2}", _modules.Count, FaultCount, OkCount));
            sb.AppendLine();
            foreach (ModuleEntry module in _modules)
            {
                sb.Append(module.Ecu.Name).Append(" (").Append(module.Ecu.Sgbd).Append("): ");
                switch (module.State)
                {
                    case ModuleState.Ok:
                        sb.AppendLine("OK");
                        break;

                    case ModuleState.Faults:
                        sb.AppendLine(module.Faults.Count.ToString(CultureInfo.InvariantCulture) + " fault(s)");
                        break;

                    case ModuleState.NoResponse:
                        sb.AppendLine("no response " + (module.Message ?? string.Empty));
                        break;

                    default:
                        sb.AppendLine("not read");
                        break;
                }

                foreach (FaultEntry fault in module.Faults)
                {
                    sb.Append("  ").Append(fault.Code).Append("  ");
                    if (!string.IsNullOrEmpty(fault.TextTranslated) && fault.TextTranslated != fault.Text)
                    {
                        sb.Append(fault.TextTranslated).Append(" [").Append(fault.Text).Append(']');
                    }
                    else
                    {
                        sb.Append(fault.Text);
                    }

                    if (!string.IsNullOrEmpty(fault.Present))
                    {
                        sb.Append(" (").Append(fault.Present).Append(')');
                    }

                    sb.AppendLine();
                }
            }

            try
            {
                Directory.CreateDirectory(reportsDir);
                string fileName = Path.Combine(reportsDir, "Scan_" + _scanTime.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + ".txt");
                File.WriteAllText(fileName, sb.ToString());
                Toast.MakeText(this, string.Format(GetString(Resource.String.pro_report_saved), Path.GetFileName(fileName)), ToastLength.Long)?.Show();
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show();
            }
        }
    }
}
