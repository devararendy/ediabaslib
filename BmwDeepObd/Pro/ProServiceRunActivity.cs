using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Android.Content;
using ColorStateList = Android.Content.Res.ColorStateList;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using BmwFileReader;
using EdiabasLib;

namespace BmwDeepObd.Pro
{
    /// <summary>
    /// Guided execution of one service function: check, (select), confirm, run, result.
    /// </summary>
    [Android.App.Activity(Label = "@string/pro_service_title",
        Name = ActivityCommon.AppNameSpace + "." + nameof(ProServiceRunActivity),
        WindowSoftInputMode = SoftInput.StateAlwaysHidden,
        ConfigurationChanges = ActivityConfigChanges)]
    public class ProServiceRunActivity : BaseActivity
    {
        public const string ExtraCloseAll = "pro_close_all";

        private enum StepType
        {
            Check,
            Select,
            Confirm,
            Result,
        }

        private enum CommState
        {
            NotTested,
            Testing,
            Ok,
            Failed,
        }

        private ProCommon.CommSettings _settings;
        private ProServiceCatalog.ServiceFunction _function;
        private VehicleProfile _profile;
        private ActivityCommon _activityCommon;
        private ProSession _session;
        private List<ProServiceCatalog.ResolvedJob> _jobs = new List<ProServiceCatalog.ResolvedJob>();
        private List<ProServiceCatalog.ResolvedJob> _supportedJobs = new List<ProServiceCatalog.ResolvedJob>();
        private readonly HashSet<string> _selectedCbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<StepType> _steps = new List<StepType>();
        private readonly List<CheckBox> _checkBoxes = new List<CheckBox>();
        private readonly bool[] _preChecks = new bool[2];
        private int _stepIndex;
        private CommState _commState = CommState.NotTested;
        private string _commMessage;
        private string _voltageText;
        private bool _running;
        private bool _resultOk;
        private string _resultTitle;
        private List<string> _resultLog = new List<string>();
        private LinearLayout _stepper;
        private LinearLayout _content;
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
            SetContentView(Resource.Layout.pro_run);
            SetResult(Android.App.Result.Canceled);

            _settings = ProCommon.CommSettings.FromIntent(Intent);
            _function = ProServiceCatalog.GetFunction(Intent.GetStringExtra(ProCommon.ExtraFunctionId));
            if (_function == null)
            {
                Finish();
                return;
            }

            _profile = string.IsNullOrEmpty(_settings.ConfigFile) ? null : VehicleProfile.Load(_settings.ConfigFile);
            _activityCommon = new ActivityCommon(this);
            _session = new ProSession(_activityCommon, _settings);

            ProCommon.SetupHeader(this, GetString(_function.TitleRes), _profile?.Title);
            _stepper = FindViewById<LinearLayout>(Resource.Id.proStepper);
            _content = FindViewById<LinearLayout>(Resource.Id.proContent);
            _primaryButton = FindViewById<Button>(Resource.Id.proPrimaryButton);
            _secondaryButton = FindViewById<Button>(Resource.Id.proSecondaryButton);
            _primaryButton.Click += (sender, args) => PrimaryClicked();
            _secondaryButton.Click += (sender, args) => SecondaryClicked();

            _steps.Add(StepType.Check);
            switch (_function.Flow)
            {
                case ProServiceCatalog.FlowType.Cbs:
                    _steps.Add(StepType.Select);
                    _steps.Add(StepType.Confirm);
                    break;

                case ProServiceCatalog.FlowType.Single:
                    _steps.Add(StepType.Confirm);
                    break;
            }
            _steps.Add(StepType.Result);

            List<VehicleStructsBmw.ServiceInfoData> infoData = ProServiceCatalog.GetInfoData(_settings.BmwDir);
            _jobs = ProServiceCatalog.ResolveFunction(_function, infoData, _profile);

            ShowStep();
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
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
                Toast.MakeText(this, Resource.String.pro_running_wait, ToastLength.Short)?.Show();
                return;
            }

            base.OnBackPressedEvent();
        }

        private StepType CurrentStep => _steps[_stepIndex];

        private void ShowStep()
        {
            BuildStepper();
            _content.RemoveAllViews();
            _checkBoxes.Clear();
            _secondaryButton.Visibility = ViewStates.Gone;

            switch (CurrentStep)
            {
                case StepType.Check:
                    ShowCheck();
                    break;

                case StepType.Select:
                    ShowSelect();
                    break;

                case StepType.Confirm:
                    ShowConfirm();
                    break;

                case StepType.Result:
                    ShowResult();
                    break;
            }
        }

        private string StepName(StepType step)
        {
            switch (step)
            {
                case StepType.Check:
                    return GetString(Resource.String.pro_step_check);

                case StepType.Select:
                    return GetString(Resource.String.pro_step_select);

                case StepType.Confirm:
                    return _function.Flow == ProServiceCatalog.FlowType.Cbs ? GetString(Resource.String.pro_step_reset) : GetString(Resource.String.pro_step_confirm);
            }

            return GetString(Resource.String.pro_step_result);
        }

        private void BuildStepper()
        {
            _stepper.RemoveAllViews();
            for (int i = 0; i < _steps.Count; i++)
            {
                LinearLayout column = new LinearLayout(this) { Orientation = Orientation.Vertical };
                column.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1);
                View bar = new View(this);
                LinearLayout.LayoutParams barParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ProCommon.Dp(this, 3));
                barParams.MarginEnd = ProCommon.Dp(this, 6);
                bar.LayoutParameters = barParams;
                bar.SetBackgroundColor(ProCommon.GetColor(this, i <= _stepIndex ? Resource.Color.pro_accent : Resource.Color.pro_border));
                column.AddView(bar);
                TextView label = Text(StepName(_steps[i]), Resource.Style.ProLabel);
                label.SetTextColor(ProCommon.GetColor(this, i == _stepIndex ? Resource.Color.pro_text : Resource.Color.pro_faint));
                ((LinearLayout.LayoutParams)label.LayoutParameters).TopMargin = ProCommon.Dp(this, 6);
                column.AddView(label);
                _stepper.AddView(column);
            }
        }

        private TextView Text(string text, int styleRes)
        {
            TextView textView = new TextView(this, null, 0, styleRes)
            {
                Text = text
            };
            textView.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            return textView;
        }

        private LinearLayout Card(int backgroundRes = 0)
        {
            LinearLayout card = new LinearLayout(this) { Orientation = Orientation.Vertical };
            card.SetBackgroundResource(backgroundRes != 0 ? backgroundRes : Resource.Drawable.pro_card_bg);
            int padding = ProCommon.Dp(this, 16);
            card.SetPadding(padding, padding, padding, padding);
            LinearLayout.LayoutParams layoutParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            layoutParams.TopMargin = ProCommon.Dp(this, 12);
            card.LayoutParameters = layoutParams;
            _content.AddView(card);
            return card;
        }

        private void AddSectionLabel(string text)
        {
            TextView label = Text(text, Resource.Style.ProLabel);
            ((LinearLayout.LayoutParams)label.LayoutParameters).TopMargin = ProCommon.Dp(this, 18);
            _content.AddView(label);
        }

        private LinearLayout IconRow(LinearLayout parent, int iconRes, int iconColorRes, string title, string sub)
        {
            LinearLayout row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            LinearLayout.LayoutParams rowParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            if (parent.ChildCount > 0)
            {
                rowParams.TopMargin = ProCommon.Dp(this, 12);
            }
            row.LayoutParameters = rowParams;

            ImageView icon = new ImageView(this);
            icon.SetImageResource(iconRes);
            icon.SetColorFilter(ProCommon.GetColor(this, iconColorRes));
            icon.LayoutParameters = new LinearLayout.LayoutParams(ProCommon.Dp(this, 22), ProCommon.Dp(this, 22));
            row.AddView(icon);

            LinearLayout texts = new LinearLayout(this) { Orientation = Orientation.Vertical };
            LinearLayout.LayoutParams textParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1);
            textParams.MarginStart = ProCommon.Dp(this, 12);
            texts.LayoutParameters = textParams;
            texts.AddView(Text(title, Resource.Style.ProText));
            if (!string.IsNullOrEmpty(sub))
            {
                texts.AddView(Text(sub, Resource.Style.ProMuted));
            }
            row.AddView(texts);
            parent.AddView(row);
            return row;
        }

        private CheckBox AddCheckBox(LinearLayout parent, string title, string sub, bool isChecked, Action<bool> changed)
        {
            LinearLayout row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            LinearLayout.LayoutParams rowParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            if (parent.ChildCount > 0)
            {
                rowParams.TopMargin = ProCommon.Dp(this, 8);
            }
            row.LayoutParameters = rowParams;

            CheckBox checkBox = new CheckBox(this)
            {
                Checked = isChecked
            };
            checkBox.ButtonTintList = ColorStateList.ValueOf(ProCommon.GetColor(this, Resource.Color.pro_accent));
            row.AddView(checkBox);

            LinearLayout texts = new LinearLayout(this) { Orientation = Orientation.Vertical };
            LinearLayout.LayoutParams textParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1);
            textParams.MarginStart = ProCommon.Dp(this, 4);
            texts.LayoutParameters = textParams;
            texts.AddView(Text(title, Resource.Style.ProText));
            if (!string.IsNullOrEmpty(sub))
            {
                texts.AddView(Text(sub, Resource.Style.ProMuted));
            }
            row.AddView(texts);
            row.Click += (sender, args) => checkBox.Checked = !checkBox.Checked;
            checkBox.CheckedChange += (sender, args) => changed?.Invoke(args.IsChecked);
            parent.AddView(row);
            return checkBox;
        }

        private void AddWarning(int textRes)
        {
            if (textRes == 0)
            {
                return;
            }

            LinearLayout card = Card(Resource.Drawable.pro_banner_warn_bg);
            IconRow(card, Resource.Drawable.pro_ic_warning, Resource.Color.pro_accent, GetString(textRes), null);
        }

        private void ShowCheck()
        {
            LinearLayout vehicleCard = Card();
            IconRow(vehicleCard, Resource.Drawable.pro_ic_car, Resource.Color.pro_accent,
                _profile?.Title ?? GetString(Resource.String.pro_vehicle_none),
                string.IsNullOrEmpty(_profile?.Vin) ? _profile?.SubTitle : string.Format(GetString(Resource.String.pro_vin_format), _profile.Vin));
            foreach (VehicleProfile.EcuEntry ecu in _jobs.Select(x => x.Ecu).Distinct())
            {
                IconRow(vehicleCard, Resource.Drawable.pro_ic_code, Resource.Color.pro_muted,
                    string.Format(GetString(Resource.String.pro_check_ecu), ecu.Name), ecu.Sgbd);
            }

            AddSectionLabel(GetString(Resource.String.pro_check_preconditions));
            LinearLayout checkCard = Card();
            _checkBoxes.Add(AddCheckBox(checkCard,
                GetString(_function.Flow == ProServiceCatalog.FlowType.Status ? Resource.String.pro_check_ignition_on : Resource.String.pro_check_ignition),
                null, _preChecks[0], isChecked =>
                {
                    _preChecks[0] = isChecked;
                    UpdateCheckButtons();
                }));
            if (_function.Flow != ProServiceCatalog.FlowType.Status)
            {
                _checkBoxes.Add(AddCheckBox(checkCard, GetString(Resource.String.pro_check_battery), GetString(Resource.String.pro_check_battery_sub),
                    _preChecks[1], isChecked =>
                    {
                        _preChecks[1] = isChecked;
                        UpdateCheckButtons();
                    }));
            }

            AddSectionLabel(GetString(Resource.String.pro_check_communication));
            LinearLayout commCard = Card();
            int iconRes = Resource.Drawable.pro_ic_search;
            int colorRes = Resource.Color.pro_muted;
            string title = GetString(Resource.String.pro_comm_not_tested);
            switch (_commState)
            {
                case CommState.Testing:
                    title = GetString(Resource.String.pro_comm_testing);
                    colorRes = Resource.Color.pro_accent;
                    break;

                case CommState.Ok:
                    iconRes = Resource.Drawable.pro_ic_check;
                    colorRes = Resource.Color.pro_ok;
                    title = GetString(Resource.String.pro_comm_ok);
                    break;

                case CommState.Failed:
                    iconRes = Resource.Drawable.pro_ic_error;
                    colorRes = Resource.Color.pro_danger;
                    title = GetString(Resource.String.pro_comm_failed);
                    break;
            }

            string sub = _commMessage;
            if (!string.IsNullOrEmpty(_voltageText))
            {
                sub = string.IsNullOrEmpty(sub) ? _voltageText : sub + "\n" + _voltageText;
            }
            IconRow(commCard, iconRes, colorRes, title, sub);

            UpdateCheckButtons();
        }

        private void UpdateCheckButtons()
        {
            if (CurrentStep != StepType.Check)
            {
                return;
            }

            if (_commState != CommState.Ok)
            {
                _primaryButton.Text = GetString(_commState == CommState.Failed ? Resource.String.pro_comm_retry : Resource.String.pro_comm_test);
                _primaryButton.Enabled = _commState != CommState.Testing;
                return;
            }

            _primaryButton.Text = GetString(Resource.String.pro_continue);
            _primaryButton.Enabled = _checkBoxes.All(x => x.Checked);
        }

        private void ShowSelect()
        {
            AddWarning(_function.WarningRes);
            AddSectionLabel(GetString(Resource.String.pro_select_items));
            LinearLayout card = Card();
            foreach (ProServiceCatalog.CbsItem cbsItem in ProServiceCatalog.CbsItems)
            {
                ProServiceCatalog.ResolvedJob job = _supportedJobs.FirstOrDefault(x => x.Id == cbsItem.Id);
                if (job == null)
                {
                    continue;
                }

                string id = cbsItem.Id;
                AddCheckBox(card, GetString(cbsItem.TitleRes), job.Ecu.Name + " · " + job.Ecu.Sgbd, _selectedCbs.Contains(id), isChecked =>
                {
                    if (isChecked)
                    {
                        _selectedCbs.Add(id);
                    }
                    else
                    {
                        _selectedCbs.Remove(id);
                    }

                    UpdateSelectButton();
                });
            }

            UpdateSelectButton();
        }

        private void UpdateSelectButton()
        {
            _primaryButton.Text = string.Format(GetString(Resource.String.pro_reset_selected), _selectedCbs.Count);
            _primaryButton.Enabled = _selectedCbs.Count > 0;
        }

        private List<ProServiceCatalog.ResolvedJob> JobsToRun()
        {
            if (_function.Flow == ProServiceCatalog.FlowType.Cbs)
            {
                List<ProServiceCatalog.ResolvedJob> jobs = new List<ProServiceCatalog.ResolvedJob>();
                foreach (ProServiceCatalog.CbsItem cbsItem in ProServiceCatalog.CbsItems)
                {
                    if (!_selectedCbs.Contains(cbsItem.Id))
                    {
                        continue;
                    }

                    ProServiceCatalog.ResolvedJob job = _supportedJobs.FirstOrDefault(x => x.Id == cbsItem.Id);
                    if (job != null)
                    {
                        jobs.Add(job);
                    }
                }

                return jobs;
            }

            ProServiceCatalog.ResolvedJob first = _supportedJobs.FirstOrDefault();
            return first != null ? new List<ProServiceCatalog.ResolvedJob> { first } : new List<ProServiceCatalog.ResolvedJob>();
        }

        private void ShowConfirm()
        {
            if (_running)
            {
                LinearLayout runCard = Card();
                ProgressBar progress = new ProgressBar(this) { Indeterminate = true };
                progress.IndeterminateTintList = ColorStateList.ValueOf(ProCommon.GetColor(this, Resource.Color.pro_accent));
                runCard.AddView(progress);
                TextView text = Text(GetString(Resource.String.pro_running), Resource.Style.ProText);
                text.Gravity = GravityFlags.Center;
                text.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
                runCard.AddView(text);
                _primaryButton.Text = GetString(Resource.String.pro_running);
                _primaryButton.Enabled = false;
                return;
            }

            if (_function.Flow != ProServiceCatalog.FlowType.Cbs)
            {
                AddWarning(_function.WarningRes);
            }

            AddSectionLabel(GetString(Resource.String.pro_confirm_jobs));
            LinearLayout card = Card();
            foreach (ProServiceCatalog.ResolvedJob job in JobsToRun())
            {
                ProServiceCatalog.CbsItem cbsItem = ProServiceCatalog.CbsItems.FirstOrDefault(x => x.Id == job.Id);
                string title = cbsItem != null ? GetString(cbsItem.TitleRes) : GetString(_function.TitleRes);
                LinearLayout row = IconRow(card, cbsItem?.IconRes ?? _function.IconRes, Resource.Color.pro_accent, title, job.Display);
                TextView sub = (TextView)((LinearLayout)row.GetChildAt(1)).GetChildAt(1);
                sub.Typeface = Android.Graphics.Typeface.Monospace;
            }

            TextView hint = Text(GetString(Resource.String.pro_confirm_hint), Resource.Style.ProMuted);
            ((LinearLayout.LayoutParams)hint.LayoutParameters).TopMargin = ProCommon.Dp(this, 12);
            _content.AddView(hint);

            _primaryButton.Text = GetString(_function.Flow == ProServiceCatalog.FlowType.Cbs ? Resource.String.pro_reset_now : Resource.String.pro_run_now);
            _primaryButton.Enabled = true;
        }

        private void ShowResult()
        {
            LinearLayout header = Card(_resultOk ? Resource.Drawable.pro_card_bg : Resource.Drawable.pro_banner_danger_bg);
            IconRow(header, _resultOk ? Resource.Drawable.pro_ic_check : Resource.Drawable.pro_ic_error,
                _resultOk ? Resource.Color.pro_ok : Resource.Color.pro_danger, _resultTitle, DateTime.Now.ToString("g", CultureInfo.CurrentCulture));

            AddSectionLabel(GetString(Resource.String.pro_result_log));
            LinearLayout logCard = Card();
            foreach (string line in _resultLog)
            {
                TextView text = Text(line, Resource.Style.ProMono);
                text.TextSize = 12;
                logCard.AddView(text);
            }

            _secondaryButton.Visibility = ViewStates.Visible;
            _secondaryButton.Text = GetString(Resource.String.pro_back_to_list);
            _primaryButton.Text = GetString(Resource.String.pro_done);
            _primaryButton.Enabled = true;
        }

        private void PrimaryClicked()
        {
            switch (CurrentStep)
            {
                case StepType.Check:
                    if (_commState != CommState.Ok)
                    {
                        TestCommunication();
                        return;
                    }

                    if (_function.Flow == ProServiceCatalog.FlowType.Status)
                    {
                        RunJobs();
                        return;
                    }

                    if (_function.Flow == ProServiceCatalog.FlowType.Cbs)
                    {
                        _selectedCbs.Clear();
                        foreach (ProServiceCatalog.CbsItem cbsItem in ProServiceCatalog.CbsItems)
                        {
                            bool preselect = _function.Id == ProServiceCatalog.FunctionBrakePads ? cbsItem.PreselectBrakes : cbsItem.PreselectOil;
                            if (preselect && _supportedJobs.Any(x => x.Id == cbsItem.Id))
                            {
                                _selectedCbs.Add(cbsItem.Id);
                            }
                        }
                    }

                    _stepIndex++;
                    ShowStep();
                    return;

                case StepType.Select:
                    _stepIndex++;
                    ShowStep();
                    return;

                case StepType.Confirm:
                    new AlertDialog.Builder(this)
                        .SetTitle(_function.TitleRes)
                        .SetMessage(Resource.String.pro_confirm_question)
                        .SetPositiveButton(Resource.String.button_yes, (sender, args) => RunJobs())
                        .SetNegativeButton(Resource.String.button_no, (sender, args) => { })
                        .Show();
                    return;

                case StepType.Result:
                    Intent intent = new Intent();
                    intent.PutExtra(ExtraCloseAll, true);
                    SetResult(Android.App.Result.Ok, intent);
                    Finish();
                    return;
            }
        }

        private void SecondaryClicked()
        {
            if (CurrentStep == StepType.Result)
            {
                Finish();
            }
        }

        private void TestCommunication()
        {
            if (!_session.IsInterfaceSelected)
            {
                _commState = CommState.Failed;
                _commMessage = GetString(Resource.String.pro_comm_no_interface);
                ShowStep();
                return;
            }

            _commState = CommState.Testing;
            _commMessage = null;
            _voltageText = null;
            _running = true;
            ShowStep();

            List<ProServiceCatalog.ResolvedJob> jobs = _jobs;
            ProSession session = _session;
            VehicleProfile profile = _profile;
            Thread thread = new Thread(() =>
            {
                bool ok = false;
                string message = null;
                string voltage = null;
                List<ProServiceCatalog.ResolvedJob> supported = new List<ProServiceCatalog.ResolvedJob>();
                try
                {
                    VehicleProfile.EcuEntry firstEcu = jobs.Select(x => x.Ecu).FirstOrDefault();
                    if (firstEcu == null)
                    {
                        message = GetString(Resource.String.pro_unavail_vehicle);
                    }
                    else
                    {
                        List<Dictionary<string, EdiabasNet.ResultData>> identResults = session.RunJob(firstEcu.Sgbd, "IDENT", string.Empty);
                        if (!ProSession.IsJobOk(identResults))
                        {
                            message = string.Format(GetString(Resource.String.pro_comm_ecu_status), firstEcu.Name, ProSession.JobStatus(identResults) ?? "-");
                        }
                        else
                        {
                            foreach (ProServiceCatalog.ResolvedJob job in jobs)
                            {
                                if (session.HasJob(job.Ecu.Sgbd, job.Job))
                                {
                                    supported.Add(job);
                                }
                            }

                            if (supported.Count == 0)
                            {
                                message = GetString(Resource.String.pro_comm_not_supported);
                            }
                            else
                            {
                                ok = true;
                                message = string.Format(GetString(Resource.String.pro_comm_ecu_ok), firstEcu.Name);
                            }
                        }

                        voltage = ReadBatteryVoltage(session, profile);
                    }
                }
                catch (Exception ex)
                {
                    message = ProSession.ShortError(ex);
                }

                RunOnUiThread(() =>
                {
                    if (_activityDestroyed)
                    {
                        return;
                    }

                    _running = false;
                    _supportedJobs = supported;
                    _commState = ok ? CommState.Ok : CommState.Failed;
                    _commMessage = message;
                    if (!string.IsNullOrEmpty(voltage))
                    {
                        _voltageText = string.Format(GetString(Resource.String.pro_comm_voltage), voltage);
                        ProStore.SetString(this, _settings.ConfigFile, ProStore.KeyBattery, voltage);
                    }

                    ShowStep();
                });
            });
            thread.Start();
        }

        /// <summary>
        /// Best effort battery voltage: adapter measurement first, then the engine ECU (if it offers a voltage job).
        /// </summary>
        public static string ReadBatteryVoltage(ProSession session, VehicleProfile profile)
        {
            try
            {
                double? adapterVoltage = session.AdapterVoltage;
                if (adapterVoltage.HasValue && adapterVoltage.Value > 5.0 && adapterVoltage.Value < 20.0)
                {
                    return string.Format(CultureInfo.InvariantCulture, "{0:0.0} V", adapterVoltage.Value);
                }

                VehicleProfile.EcuEntry dme = profile?.FindByGroup("D_MOTOR") ?? profile?.FindByGroup("G_MOTOR");
                if (dme == null)
                {
                    return null;
                }

                const string voltageJob = "STATUS_UBATT";
                if (!session.HasJob(dme.Sgbd, voltageJob))
                {
                    return null;
                }

                List<Dictionary<string, EdiabasNet.ResultData>> results = session.RunJob(dme.Sgbd, voltageJob, string.Empty);
                if (!ProSession.IsJobOk(results))
                {
                    return null;
                }

                foreach (Dictionary<string, EdiabasNet.ResultData> resultDict in results)
                {
                    foreach (KeyValuePair<string, EdiabasNet.ResultData> entry in resultDict)
                    {
                        if (!entry.Key.Contains("UBATT", StringComparison.OrdinalIgnoreCase) || !entry.Key.EndsWith("_WERT", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        double? value = ProSession.GetDouble(resultDict, entry.Key);
                        if (value.HasValue)
                        {
                            double volts = value.Value > 100 ? value.Value / 1000.0 : value.Value;
                            if (volts > 5.0 && volts < 20.0)
                            {
                                return string.Format(CultureInfo.InvariantCulture, "{0:0.0} V", volts);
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

        private void RunJobs()
        {
            List<ProServiceCatalog.ResolvedJob> jobs = _function.Flow == ProServiceCatalog.FlowType.Status ? _supportedJobs.Take(1).ToList() : JobsToRun();
            if (jobs.Count == 0)
            {
                return;
            }

            _running = true;
            if (CurrentStep != StepType.Confirm)
            {
                int confirmIndex = _steps.IndexOf(StepType.Confirm);
                if (confirmIndex >= 0)
                {
                    _stepIndex = confirmIndex;
                }
            }

            ShowStep();
            if (CurrentStep == StepType.Check)
            {
                _primaryButton.Text = GetString(Resource.String.pro_running);
                _primaryButton.Enabled = false;
            }

            ProSession session = _session;
            ProServiceCatalog.FlowType flow = _function.Flow;
            Thread thread = new Thread(() =>
            {
                List<string> log = new List<string>();
                bool allOk = true;
                bool oilOk = false;
                foreach (ProServiceCatalog.ResolvedJob job in jobs)
                {
                    ProServiceCatalog.CbsItem cbsItem = ProServiceCatalog.CbsItems.FirstOrDefault(x => x.Id == job.Id);
                    string name = cbsItem != null ? GetString(cbsItem.TitleRes) : GetString(_function.TitleRes);
                    try
                    {
                        List<Dictionary<string, EdiabasNet.ResultData>> results = session.RunJob(job.Ecu.Sgbd, job.Job, job.Args);
                        string status = ProSession.JobStatus(results) ?? "-";
                        bool ok = ProSession.IsJobOk(results);
                        log.Add((ok ? "✓ " : "✗ ") + name);
                        log.Add("  " + job.Display);
                        log.Add("  JOB_STATUS: " + status);
                        if (flow == ProServiceCatalog.FlowType.Status)
                        {
                            foreach (Dictionary<string, EdiabasNet.ResultData> resultDict in results.Skip(1))
                            {
                                foreach (KeyValuePair<string, EdiabasNet.ResultData> entry in resultDict)
                                {
                                    if (entry.Key.StartsWith("STAT_", StringComparison.OrdinalIgnoreCase))
                                    {
                                        log.Add("  " + entry.Key + ": " + ProSession.FormatValue(entry.Value));
                                    }
                                }
                            }
                        }

                        if (!ok)
                        {
                            allOk = false;
                        }
                        else if (job.Id == "Oel")
                        {
                            oilOk = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        allOk = false;
                        log.Add("✗ " + name);
                        log.Add("  " + job.Display);
                        log.Add("  " + ProSession.ShortError(ex));
                    }
                }

                RunOnUiThread(() =>
                {
                    if (_activityDestroyed)
                    {
                        return;
                    }

                    _running = false;
                    _resultOk = allOk;
                    _resultLog = log;
                    if (flow == ProServiceCatalog.FlowType.Cbs)
                    {
                        _resultTitle = GetString(allOk ? Resource.String.pro_result_reset_ok : Resource.String.pro_result_failed);
                    }
                    else
                    {
                        _resultTitle = GetString(allOk ? Resource.String.pro_result_ok : Resource.String.pro_result_failed);
                    }

                    if (oilOk)
                    {
                        ProStore.SetString(this, _settings.ConfigFile, ProStore.KeyOilService,
                            string.Format(GetString(Resource.String.pro_oil_reset_on), DateTime.Now.ToString("d MMM", CultureInfo.CurrentCulture)));
                    }

                    _stepIndex = _steps.Count - 1;
                    ShowStep();
                });
            });
            thread.Start();
        }
    }
}
