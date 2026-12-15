using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;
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
            Thread thread = new Thread(() =>
            {
                List<VehicleStructsBmw.ServiceInfoData> infoData = null;
                try
                {
                    infoData = ProServiceCatalog.GetInfoData(bmwDir);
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

            if (_category == ProServiceCatalog.Category.All && filter.Length == 0)
            {
                View allItem = AddItem(Resource.Drawable.pro_ic_apps, GetString(Resource.String.pro_fn_all_ista), GetString(Resource.String.pro_fn_all_ista_sub), "ISTA", true);
                allItem.Click += (sender, args) =>
                {
                    Intent intent = new Intent();
                    intent.PutExtra(ExtraOpenXmlTool, true);
                    SetResult(Android.App.Result.Ok, intent);
                    Finish();
                };
            }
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
