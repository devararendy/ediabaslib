using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using BmwFileReader;

namespace BmwDeepObd.Pro
{
    [Android.App.Activity(Label = "@string/pro_service_title",
        Name = ActivityCommon.AppNameSpace + "." + nameof(ProServiceActivity),
        WindowSoftInputMode = SoftInput.StateAlwaysHidden,
        ConfigurationChanges = ActivityConfigChanges)]
    public class ProServiceActivity : BaseActivity
    {
        public const string ExtraOpenXmlTool = "pro_open_xml_tool";
        private const int RequestRun = 1;

        private ProCommon.CommSettings _settings;
        private VehicleProfile _profile;
        private List<VehicleStructsBmw.ServiceInfoData> _infoData;
        private readonly Dictionary<string, List<ProServiceCatalog.ResolvedJob>> _resolved = new Dictionary<string, List<ProServiceCatalog.ResolvedJob>>();
        private bool _loaded;
        private List<ProIstaFunctions.IstaFunction> _istaFunctions = new List<ProIstaFunctions.IstaFunction>();
        private readonly HashSet<string> _expandedEcus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private ProServiceCatalog.Category _category = ProServiceCatalog.Category.All;
        private EditText _search;
        private LinearLayout _chips;
        private LinearLayout _list;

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
            SetContentView(Resource.Layout.pro_service);
            SetResult(Android.App.Result.Canceled);

            _settings = ProCommon.CommSettings.FromIntent(Intent);
            _profile = string.IsNullOrEmpty(_settings.ConfigFile) ? null : VehicleProfile.Load(_settings.ConfigFile);
            ProCommon.SetupHeader(this, GetString(Resource.String.pro_service_title), VehicleSubTitle());

            _search = FindViewById<EditText>(Resource.Id.proSearch);
            _chips = FindViewById<LinearLayout>(Resource.Id.proChips);
            _list = FindViewById<LinearLayout>(Resource.Id.proList);
            _search.TextChanged += (sender, args) => BuildList();

            BuildChips();
            BuildList();
            LoadDatabase();
        }

        private string VehicleSubTitle()
        {
            if (_profile == null || string.IsNullOrEmpty(_settings.ConfigFile))
            {
                return GetString(Resource.String.pro_vehicle_none);
            }

            return _profile.Title;
        }

        private void LoadDatabase()
        {
            string bmwDir = _settings.BmwDir;
            VehicleProfile profile = _profile;
            string language = LocaleUtils.GetCurrentLanguageStatic(false, this);
            Thread thread = new Thread(() =>
            {
                List<VehicleStructsBmw.ServiceInfoData> infoData = null;
                List<ProIstaFunctions.IstaFunction> istaFunctions = new List<ProIstaFunctions.IstaFunction>();
                try
                {
                    infoData = ProServiceCatalog.GetInfoData(bmwDir);
                    istaFunctions = ProIstaFunctions.Load(bmwDir, profile, language);
                }
                catch (Exception)
                {
                    // ignored
                }

                RunOnUiThread(() =>
                {
                    if (_activityDestroyed)
                    {
                        return;
                    }

                    _infoData = infoData;
                    _istaFunctions = istaFunctions;
                    _resolved.Clear();
                    foreach (ProServiceCatalog.ServiceFunction function in ProServiceCatalog.Functions)
                    {
                        _resolved[function.Id] = ProServiceCatalog.ResolveFunction(function, _infoData, _profile);
                    }

                    _loaded = true;
                    BuildList();
                });
            });
            thread.Start();
        }

        private void BuildChips()
        {
            _chips.RemoveAllViews();
            foreach (ProServiceCatalog.Category category in Enum.GetValues(typeof(ProServiceCatalog.Category)))
            {
                TextView chip = new TextView(this)
                {
                    Text = CategoryName(category),
                    TextSize = 13
                };
                bool selected = category == _category;
                chip.SetBackgroundResource(selected ? Resource.Drawable.pro_chip_on_bg : Resource.Drawable.pro_chip_bg);
                chip.SetTextColor(ProCommon.GetColor(this, selected ? Resource.Color.pro_on_accent : Resource.Color.pro_text));
                int padH = ProCommon.Dp(this, 14);
                int padV = ProCommon.Dp(this, 7);
                chip.SetPadding(padH, padV, padH, padV);
                LinearLayout.LayoutParams layoutParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
                layoutParams.MarginEnd = ProCommon.Dp(this, 8);
                chip.LayoutParameters = layoutParams;
                ProServiceCatalog.Category chipCategory = category;
                chip.Click += (sender, args) =>
                {
                    _category = chipCategory;
                    BuildChips();
                    BuildList();
                };
                _chips.AddView(chip);
            }
        }

        private string CategoryName(ProServiceCatalog.Category category)
        {
            switch (category)
            {
                case ProServiceCatalog.Category.Engine:
                    return GetString(Resource.String.pro_cat_engine);

                case ProServiceCatalog.Category.Brakes:
                    return GetString(Resource.String.pro_cat_brakes);

                case ProServiceCatalog.Category.Battery:
                    return GetString(Resource.String.pro_cat_battery);

                case ProServiceCatalog.Category.Chassis:
                    return GetString(Resource.String.pro_cat_chassis);

                case ProServiceCatalog.Category.Transmission:
                    return GetString(Resource.String.pro_cat_transmission);
            }

            return GetString(Resource.String.pro_cat_all);
        }

        private void BuildList()
        {
            _list.RemoveAllViews();
            string filter = _search.Text?.Trim() ?? string.Empty;

            foreach (ProServiceCatalog.ServiceFunction function in ProServiceCatalog.Functions)
            {
                if (_category != ProServiceCatalog.Category.All && function.Category != _category)
                {
                    continue;
                }

                string title = GetString(function.TitleRes);
                if (filter.Length > 0 && title.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                List<ProServiceCatalog.ResolvedJob> jobs = null;
                if (_loaded)
                {
                    _resolved.TryGetValue(function.Id, out jobs);
                }

                string tag;
                string sub;
                bool available = jobs != null && jobs.Count > 0;
                if (!_loaded)
                {
                    tag = "…";
                    sub = GetString(Resource.String.pro_service_loading);
                }
                else if (available)
                {
                    tag = string.Join(" ", jobs.Select(x => x.Ecu.Name).Distinct().Take(2));
                    sub = GetString(function.SubTitleRes);
                }
                else
                {
                    tag = "—";
                    sub = GetString(UnavailableReason());
                }

                View item = AddItem(function.IconRes, title, sub, tag, available || !_loaded);
                item.Click += (sender, args) => OpenFunction(function, available);
            }

            if (_category == ProServiceCatalog.Category.All)
            {
                BuildIstaList(filter);
            }
        }

        /// <summary>
        /// All ISTA procedures of the vehicle, grouped by control unit. A group opens on tap, a search opens all matching groups.
        /// </summary>
        private void BuildIstaList(string filter)
        {
            if (!_loaded)
            {
                return;
            }

            List<ProIstaFunctions.IstaFunction> functions = _istaFunctions
                .Where(x => filter.Length == 0 ||
                            x.Title.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (x.Category?.IndexOf(filter, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                            x.Ecu.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            TextView header = new TextView(this, null, 0, Resource.Style.ProLabel)
            {
                Text = string.Format(GetString(Resource.String.pro_ista_section), functions.Count)
            };
            LinearLayout.LayoutParams headerParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            headerParams.TopMargin = ProCommon.Dp(this, 22);
            header.LayoutParameters = headerParams;
            _list.AddView(header);

            if (_istaFunctions.Count > 0)
            {
                TextView hint = new TextView(this, null, 0, Resource.Style.ProMuted)
                {
                    Text = GetString(Resource.String.pro_ista_hint)
                };
                hint.SetPadding(0, ProCommon.Dp(this, 4), 0, 0);
                _list.AddView(hint);
            }

            if (functions.Count == 0)
            {
                TextView empty = new TextView(this, null, 0, Resource.Style.ProMuted)
                {
                    Text = GetString(_istaFunctions.Count == 0 ? UnavailableReason() : Resource.String.pro_ista_no_match)
                };
                empty.SetPadding(0, ProCommon.Dp(this, 8), 0, 0);
                _list.AddView(empty);
                return;
            }

            foreach (IGrouping<VehicleProfile.EcuEntry, ProIstaFunctions.IstaFunction> group in functions.GroupBy(x => x.Ecu))
            {
                VehicleProfile.EcuEntry ecu = group.Key;
                bool expanded = filter.Length > 0 || _expandedEcus.Contains(ecu.Sgbd);
                View groupItem = AddItem(Resource.Drawable.pro_ic_code, ecu.Name,
                    string.Format(GetString(Resource.String.pro_ista_group_sub), group.Count(), ecu.Sgbd), group.Count().ToString(), true);
                ImageView chevron = (ImageView)((ViewGroup)groupItem).GetChildAt(((ViewGroup)groupItem).ChildCount - 1);
                chevron.Rotation = expanded ? 90 : 0;
                groupItem.Click += (sender, args) =>
                {
                    if (!_expandedEcus.Remove(ecu.Sgbd))
                    {
                        _expandedEcus.Add(ecu.Sgbd);
                    }

                    BuildList();
                };

                if (!expanded)
                {
                    continue;
                }

                foreach (ProIstaFunctions.IstaFunction function in group.OrderBy(x => x.Category ?? string.Empty).ThenBy(x => x.Title))
                {
                    bool readOnly = function.ReadOnly;
                    string sub = string.IsNullOrEmpty(function.Category) ? ecu.Name : function.Category;
                    sub += " · " + GetString(readOnly ? Resource.String.pro_ista_read_only : Resource.String.pro_ista_writes);
                    View item = AddItem(readOnly ? Resource.Drawable.pro_ic_search : Resource.Drawable.pro_ic_wrench, function.Title, sub, ecu.Name, true);
                    LinearLayout.LayoutParams itemParams = new LinearLayout.LayoutParams((LinearLayout.LayoutParams)item.LayoutParameters)
                    {
                        LeftMargin = ProCommon.Dp(this, 16)
                    };
                    item.LayoutParameters = itemParams;
                    item.Click += (sender, args) => OpenIstaWizard(function);
                    item.LongClick += (sender, args) => OpenIstaFunction(function);
                }
            }
        }

        private void OpenIstaWizard(ProIstaFunctions.IstaFunction function)
        {
            Intent intent = new Intent(this, typeof(ProServiceRunActivity));
            _settings.PutExtras(intent);
            intent.PutExtra(ProCommon.ExtraIstaTitle, function.Title);
            intent.PutExtra(ProCommon.ExtraIstaEcuName, function.Ecu.Name);
            intent.PutExtra(ProCommon.ExtraIstaSgbd, function.Sgbd);
            intent.PutExtra(ProCommon.ExtraIstaGroupSgbd, function.Ecu.GroupSgbd);
            intent.PutExtra(ProCommon.ExtraIstaJobs, function.JobList.ToArray());
            StartActivityForResult(intent, RequestRun);
        }

        /// <summary>
        /// Expert access (long press): the raw jobs in the EDIABAS tool.
        /// </summary>
        private void OpenIstaFunction(ProIstaFunctions.IstaFunction function)
        {
            if (_settings.Interface == ActivityCommon.InterfaceType.None)
            {
                Toast.MakeText(this, Resource.String.pro_comm_no_interface, ToastLength.Long)?.Show();
                return;
            }

            new AlertDialog.Builder(this)
                .SetTitle(function.Title)
                .SetMessage(string.Format(GetString(Resource.String.pro_ista_open_question), function.Ecu.Name, function.JobList.Count) + "\n\n" +
                            GetString(Resource.String.xml_tool_service_jobs_warning))
                .SetPositiveButton(Resource.String.button_yes, (sender, args) => StartEdiabasTool(function))
                .SetNegativeButton(Resource.String.button_no, (sender, args) => { })
                .Show();
        }

        private void StartEdiabasTool(ProIstaFunctions.IstaFunction function)
        {
            Intent intent = new Intent(this, typeof(EdiabasToolActivity));
            intent.PutExtra(EdiabasToolActivity.ExtraInitDir, _settings.EcuDir);
            intent.PutExtra(EdiabasToolActivity.ExtraAppDataDir, _settings.AppDataDir);
            if (_settings.Interface == ActivityCommon.InterfaceType.Simulation && !string.IsNullOrEmpty(_settings.SimulationDir))
            {
                intent.PutExtra(EdiabasToolActivity.ExtraSimulationDir, _settings.SimulationDir);
            }

            string configDir = string.IsNullOrEmpty(_settings.ConfigFile) ? null : System.IO.Path.GetDirectoryName(_settings.ConfigFile);
            if (!string.IsNullOrEmpty(configDir))
            {
                intent.PutExtra(EdiabasToolActivity.ExtraConfigDir, configDir);
            }

            intent.PutExtra(EdiabasToolActivity.ExtraSgbdFile, System.IO.Path.Combine(_settings.EcuDir, function.Sgbd));
            intent.PutExtra(EdiabasToolActivity.ExtraJobList, function.JobList.ToArray());
            intent.PutExtra(EdiabasToolActivity.ExtraInterface, (int)_settings.Interface);
            intent.PutExtra(EdiabasToolActivity.ExtraDeviceName, _settings.DeviceName);
            intent.PutExtra(EdiabasToolActivity.ExtraDeviceAddress, _settings.DeviceAddress);
            intent.PutExtra(EdiabasToolActivity.ExtraEnetIp, _settings.EnetIp);
            intent.PutExtra(EdiabasToolActivity.ExtraElmWifiIp, _settings.ElmWifiIp);
            intent.PutExtra(EdiabasToolActivity.ExtraDeepObdWifiIp, _settings.DeepObdWifiIp);
            StartActivity(intent);
        }

        private int UnavailableReason()
        {
            if (string.IsNullOrEmpty(_settings.ConfigFile) || _profile == null || !_profile.HasEcus)
            {
                return Resource.String.pro_unavail_no_vehicle;
            }

            if (_infoData == null)
            {
                return Resource.String.pro_unavail_no_database;
            }

            return Resource.String.pro_unavail_vehicle;
        }

        private View AddItem(int iconRes, string title, string sub, string tag, bool enabled)
        {
            View item = LayoutInflater.Inflate(Resource.Layout.pro_service_item, _list, false);
            item.FindViewById<ImageView>(Resource.Id.proItemIcon).SetImageResource(iconRes);
            item.FindViewById<TextView>(Resource.Id.proItemTitle).Text = title;
            item.FindViewById<TextView>(Resource.Id.proItemSub).Text = sub;
            item.FindViewById<TextView>(Resource.Id.proItemTag).Text = tag;
            item.Alpha = enabled ? 1.0f : 0.5f;
            _list.AddView(item);
            return item;
        }

        private void OpenFunction(ProServiceCatalog.ServiceFunction function, bool available)
        {
            if (!_loaded)
            {
                return;
            }

            if (!available)
            {
                Toast.MakeText(this, UnavailableReason(), ToastLength.Long)?.Show();
                return;
            }

            Intent intent = new Intent(this, typeof(ProServiceRunActivity));
            _settings.PutExtras(intent);
            intent.PutExtra(ProCommon.ExtraFunctionId, function.Id);
            StartActivityForResult(intent, RequestRun);
        }

        protected override void OnActivityResult(int requestCode, Android.App.Result resultCode, Intent data)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            if (requestCode == RequestRun && resultCode == Android.App.Result.Ok && data != null &&
                data.GetBooleanExtra(ProServiceRunActivity.ExtraCloseAll, false))
            {
                SetResult(Android.App.Result.Ok, new Intent());
                Finish();
            }
        }
    }
}
