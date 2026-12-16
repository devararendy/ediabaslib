using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Android.Content;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Core.Content;

namespace BmwDeepObd.Mcp
{
    /// <summary>
    /// Keeps the MCP server running while the user works in another app (Termux, browser, ...).
    /// </summary>
    [Android.App.Service(
        Label = "@string/app_name",
        Name = ActivityCommon.AppNameSpace + "." + nameof(McpService),
        Exported = false,
        ForegroundServiceType = Android.Content.PM.ForegroundService.TypeConnectedDevice
    )]
    public class McpService : Android.App.Service
    {
        public const string ActionStart = "McpService.action.START";
        public const string ActionStop = "McpService.action.STOP";
        private const int NotificationId = 10021;

        private ActivityCommon _activityCommon;
        private McpTools _tools;
        private Handler _handler;

        /// <summary>
        /// Starts (or restarts with the current settings) the MCP server.
        /// </summary>
        public static void Start(Context context)
        {
            try
            {
                Intent intent = new Intent(context, typeof(McpService));
                intent.SetAction(ActionStart);
                ContextCompat.StartForegroundService(context, intent);
            }
            catch (Exception ex)
            {
                McpServer.AddLog(null, "Service start failed: " + ex.Message, true);
            }
        }

        public static void Stop(Context context)
        {
            try
            {
                Intent intent = new Intent(context, typeof(McpService));
                intent.SetAction(ActionStop);
                context.StartService(intent);
            }
            catch (Exception)
            {
                McpServer.Stop();
            }
        }

        public override void OnCreate()
        {
            base.OnCreate();
            _handler = new Handler(Looper.MainLooper);
            _activityCommon = new ActivityCommon(this);
            _tools = new McpTools(this, _activityCommon)
            {
                ConfirmHandler = (title, text) => McpConfirm.Request(this, title, text)
            };
            McpServer.StateChanged += OnStateChanged;
        }

        public override Android.App.StartCommandResult OnStartCommand(Intent intent, Android.App.StartCommandFlags flags, int startId)
        {
            string action = intent?.Action ?? ActionStart;
            if (action == ActionStop)
            {
                McpServer.Stop();
                StopForegroundCompat();
                StopSelf();
                return Android.App.StartCommandResult.NotSticky;
            }

            McpConfig config = McpConfig.Load(this);
            if (!config.Enabled)
            {   // restarted by Android after the user turned the server off
                McpServer.Stop();
                StopForegroundCompat();
                StopSelf();
                return Android.App.StartCommandResult.NotSticky;
            }

            try
            {
                ServiceCompat.StartForeground(this, NotificationId, BuildNotification(config), (int)Android.Content.PM.ForegroundService.TypeConnectedDevice);
            }
            catch (Exception ex)
            {
                McpServer.AddLog(null, "Foreground service failed: " + ex.Message, true);
            }

            string version = null;
            try
            {
                version = _activityCommon.GetPackageInfo()?.VersionName;
            }
            catch (Exception)
            {
                // ignored
            }

            if (!McpServer.Start(config, _tools, version))
            {
                StopForegroundCompat();
                StopSelf();
                return Android.App.StartCommandResult.NotSticky;
            }

            UpdateNotification();
            // Android starts the server again if it had to stop the app
            return Android.App.StartCommandResult.Sticky;
        }

        public override IBinder OnBind(Intent intent)
        {
            return null;
        }

        public override void OnDestroy()
        {
            McpServer.StateChanged -= OnStateChanged;
            McpServer.Stop();
            NotificationManagerCompat.From(this).Cancel(NotificationId);
            _activityCommon?.Dispose();
            _activityCommon = null;
            base.OnDestroy();
        }

        private void OnStateChanged()
        {
            _handler?.Post(UpdateNotification);
        }

        private void UpdateNotification()
        {
            McpServer server = McpServer.Instance;
            if (server == null)
            {
                return;
            }

            try
            {
                NotificationManagerCompat.From(this).Notify(NotificationId, BuildNotification(server.Config));
            }
            catch (Exception)
            {
                // ignored
            }
        }

        private void StopForegroundCompat()
        {
            try
            {
                ServiceCompat.StopForeground(this, ServiceCompat.StopForegroundRemove);
            }
            catch (Exception)
            {
                // ignored
            }
        }

        public static string AddressText(McpConfig config)
        {
            if (!config.AllowNetwork)
            {
                return "127.0.0.1:" + config.Port.ToString(CultureInfo.InvariantCulture);
            }

            List<KeyValuePair<string, string>> addresses = McpServer.GetLocalAddresses();
            string address = addresses.Select(x => x.Value).FirstOrDefault() ?? "0.0.0.0";
            return address + ":" + config.Port.ToString(CultureInfo.InvariantCulture);
        }

        private Android.App.Notification BuildNotification(McpConfig config)
        {
            Context resourceContext = LocaleUtils.GetLocaleContext(this);
            string text = McpTools.CallActive
                ? resourceContext.GetString(Resource.String.pro_mcp_notification_busy)
                : string.Format(resourceContext.GetString(Resource.String.pro_mcp_notification_text), AddressText(config));

            Intent openIntent = new Intent(this, typeof(Pro.ProMcpActivity));
            openIntent.SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
            Android.App.PendingIntentFlags intentFlags = Android.App.PendingIntentFlags.UpdateCurrent;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
            {
                intentFlags |= Android.App.PendingIntentFlags.Immutable;
            }

            Android.App.PendingIntent openPending = Android.App.PendingIntent.GetActivity(this, 0, openIntent, intentFlags);
            Intent stopIntent = new Intent(this, typeof(McpService));
            stopIntent.SetAction(ActionStop);
            Android.App.PendingIntent stopPending = Android.App.PendingIntent.GetService(this, 1, stopIntent, intentFlags);

            return new NotificationCompat.Builder(this, ActivityCommon.NotificationChannelCommunication)
                .SetContentTitle(resourceContext.GetString(Resource.String.pro_mcp_notification_title))
                .SetContentText(text)
                .SetSmallIcon(Resource.Drawable.ic_stat_obd)
                .SetContentIntent(openPending)
                .AddAction(0, resourceContext.GetString(Resource.String.pro_mcp_stop), stopPending)
                .SetOnlyAlertOnce(true)
                .SetOngoing(true)
                .SetPriority(NotificationCompat.PriorityLow)
                .SetCategory(NotificationCompat.CategoryService)
                .Build();
        }
    }

    /// <summary>
    /// Approval of a write job on the device: a notification and, if possible, the approval screen.
    /// </summary>
    public static class McpConfirm
    {
        public const string ExtraId = "mcp_confirm_id";
        private const int TimeoutMs = 120000;
        private const int NotificationBaseId = 10100;

        private class Pending
        {
            public string Title { get; set; }
            public string Text { get; set; }
            public bool Approved { get; set; }
            public ManualResetEventSlim Done { get; } = new ManualResetEventSlim(false);
        }

        private static readonly Dictionary<int, Pending> PendingDict = new Dictionary<int, Pending>();
        private static int _nextId;

        public static bool Request(Context context, string title, string text)
        {
            Pending pending = new Pending { Title = title, Text = text };
            int id;
            lock (PendingDict)
            {
                id = ++_nextId;
                PendingDict[id] = pending;
            }

            int notificationId = NotificationBaseId + (id % 50);
            try
            {
                Intent intent = new Intent(context, typeof(McpConfirmActivity));
                intent.PutExtra(ExtraId, id);
                intent.SetFlags(ActivityFlags.NewTask | ActivityFlags.MultipleTask);
                Android.App.PendingIntentFlags intentFlags = Android.App.PendingIntentFlags.UpdateCurrent;
                if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
                {
                    intentFlags |= Android.App.PendingIntentFlags.Immutable;
                }

                Android.App.PendingIntent pendingIntent = Android.App.PendingIntent.GetActivity(context, id, intent, intentFlags);
                Context resourceContext = LocaleUtils.GetLocaleContext(context);
                Android.App.Notification notification = new NotificationCompat.Builder(context, ActivityCommon.NotificationChannelCustomHigh)
                    .SetContentTitle(resourceContext.GetString(Resource.String.pro_mcp_confirm_notification))
                    .SetContentText(title)
                    .SetStyle(new NotificationCompat.BigTextStyle().BigText(title + "\n" + text))
                    .SetSmallIcon(Resource.Drawable.ic_stat_obd)
                    .SetContentIntent(pendingIntent)
                    .SetAutoCancel(true)
                    .SetPriority(NotificationCompat.PriorityHigh)
                    .SetCategory(NotificationCompat.CategoryAlarm)
                    .Build();
                NotificationManagerCompat.From(context).Notify(notificationId, notification);

                // works while Deep OBD is in front, otherwise the user taps the notification
                context.StartActivity(intent);
            }
            catch (Exception)
            {
                // the notification is enough
            }

            bool approved = false;
            try
            {
                if (pending.Done.Wait(TimeoutMs))
                {
                    approved = pending.Approved;
                }
            }
            finally
            {
                lock (PendingDict)
                {
                    PendingDict.Remove(id);
                }

                try
                {
                    NotificationManagerCompat.From(context).Cancel(notificationId);
                }
                catch (Exception)
                {
                    // ignored
                }
            }

            return approved;
        }

        public static bool GetRequest(int id, out string title, out string text)
        {
            lock (PendingDict)
            {
                if (PendingDict.TryGetValue(id, out Pending pending))
                {
                    title = pending.Title;
                    text = pending.Text;
                    return true;
                }
            }

            title = null;
            text = null;
            return false;
        }

        public static void Complete(int id, bool approved)
        {
            lock (PendingDict)
            {
                if (PendingDict.TryGetValue(id, out Pending pending) && !pending.Done.IsSet)
                {
                    pending.Approved = approved;
                    pending.Done.Set();
                }
            }
        }
    }
}
