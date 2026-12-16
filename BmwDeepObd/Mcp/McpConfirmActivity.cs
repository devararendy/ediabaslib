using System;
using Android.OS;
using Android.Views;
using Android.Widget;
using BmwDeepObd.Pro;

namespace BmwDeepObd.Mcp
{
    /// <summary>
    /// Lets the user approve or deny a write job that an AI assistant requested through the MCP server.
    /// </summary>
    [Android.App.Activity(Label = "@string/pro_mcp_confirm_title",
        Name = ActivityCommon.AppNameSpace + "." + nameof(McpConfirmActivity),
        ExcludeFromRecents = true,
        WindowSoftInputMode = SoftInput.StateAlwaysHidden,
        ConfigurationChanges = ActivityConfigChanges)]
    public class McpConfirmActivity : BaseActivity
    {
        private int _id;
        private bool _answered;

        public override void ShowActionBar(bool show = true)
        {
            base.ShowActionBar(false);
        }

        protected override void OnCreate(Bundle savedInstanceState)
        {
            SetTheme();
            base.OnCreate(savedInstanceState);
            _allowTitleHiding = false;
            ShowActionBar(false);
            SetContentView(Resource.Layout.pro_mcp_confirm);
            ProCommon.SetupHeader(this, GetString(Resource.String.pro_mcp_confirm_title), GetString(Resource.String.pro_mcp_subtitle));

            _id = Intent?.GetIntExtra(McpConfirm.ExtraId, 0) ?? 0;
            if (!McpConfirm.GetRequest(_id, out string title, out string text))
            {
                Toast.MakeText(this, Resource.String.pro_mcp_confirm_expired, ToastLength.Short)?.Show();
                _answered = true;
                Finish();
                return;
            }

            FindViewById<TextView>(Resource.Id.mcpConfirmTitle).Text = title;
            FindViewById<TextView>(Resource.Id.mcpConfirmText).Text = text;
            FindViewById<TextView>(Resource.Id.mcpConfirmTimeout).Text = GetString(Resource.String.pro_mcp_confirm_timeout);
            FindViewById<Button>(Resource.Id.mcpConfirmAllow).Click += (sender, args) => Answer(true);
            FindViewById<Button>(Resource.Id.mcpConfirmDeny).Click += (sender, args) => Answer(false);
        }

        protected override void OnDestroy()
        {
            if (!_answered && _id != 0)
            {   // closed without a decision
                McpConfirm.Complete(_id, false);
            }

            base.OnDestroy();
        }

        public override void OnBackPressedEvent()
        {
            Answer(false);
        }

        private void Answer(bool approved)
        {
            if (_answered)
            {
                return;
            }

            _answered = true;
            McpConfirm.Complete(_id, approved);
            try
            {
                Finish();
            }
            catch (Exception)
            {
                // ignored
            }
        }
    }
}
