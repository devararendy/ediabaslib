using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Android.Content;
using BmwDeepObd.Pro;
using EdiabasLib;

namespace BmwDeepObd.Mcp
{
    /// <summary>
    /// The diagnostic tools offered by the MCP server. Calls are serialized: the adapter has one connection.
    /// Read jobs run directly, write jobs require the "allow write jobs" setting and an approval on the device.
    /// </summary>
    public class McpTools
    {
        public const string Instructions =
            "Deep OBD connects to a BMW vehicle through an OBD adapter and runs EDIABAS jobs of the control unit description files (SGBD). " +
            "Start with get_status and list_ecus. read_faults reads the fault memory, read_vehicle_data mileage, battery and oil service. " +
            "Use list_jobs and describe_job to find STATUS_* jobs for live values and run them with run_job or sample them over time with monitor_job. " +
            "Texts of the control units are mostly German. " +
            "Jobs that change the vehicle (reset, adaptation, coding, clearing faults) only run when the user allowed write jobs in the app and approves each call on the phone; " +
            "explain to the user what a write job does before calling it. Ignition must be on for most jobs.";

        private const int CallLockTimeoutMs = 5 * 60 * 1000;
        private const int MaxMonitorSamples = 300;
        private const int MaxMonitorDurationMs = 180000;
        private const int MaxBinaryBytes = 128;

        public class CallResult
        {
            public string Text { get; set; }
            public bool Error { get; set; }
        }

        public class ToolArgumentException : Exception
        {
            public ToolArgumentException(string message) : base(message)
            {
            }
        }

        private class ToolException : Exception
        {
            public ToolException(string message) : base(message)
            {
            }
        }

        private class ToolDef
        {
            public string Name { get; set; }
            public string Title { get; set; }
            public string Description { get; set; }
            public JsonObject Properties { get; set; } = new JsonObject();
            public string[] Required { get; set; } = Array.Empty<string>();
            public bool ReadOnly { get; set; } = true;
            public bool Destructive { get; set; }
            public bool UsesAdapter { get; set; } = true;
            public Func<JsonObject, McpConfig, string, JsonNode> Handler { get; set; }
        }

        private class EcuTarget
        {
            public string Name { get; set; }
            public string Sgbd { get; set; }
            public string Group { get; set; }
        }

        private static ProCommon.CommSettings _commSettings;
        private static string _commSettingsKey;

        /// <summary>
        /// Communication settings of the app, updated by the main screen.
        /// </summary>
        public static ProCommon.CommSettings CommSettings => _commSettings;

        /// <summary>
        /// Sets the communication settings of the app and stores them when they changed.
        /// </summary>
        public static void UpdateCommSettings(Context context, ProCommon.CommSettings settings)
        {
            if (settings == null)
            {
                return;
            }

            string key = string.Join("|", settings.AppDataDir, settings.EcuDir, settings.BmwDir, settings.ConfigFile, settings.SimulationDir,
                settings.Interface, settings.DeviceName, settings.DeviceAddress, settings.EnetIp, settings.ElmWifiIp, settings.DeepObdWifiIp,
                ActivityCommon.SelectedManufacturer);
            _commSettings = settings;
            if (key != _commSettingsKey)
            {
                _commSettingsKey = key;
                McpConfig.SaveCommSettings(context, settings);
            }
        }

        private static int _callActive;

        /// <summary>
        /// An MCP call currently uses the adapter.
        /// </summary>
        public static bool CallActive => Volatile.Read(ref _callActive) != 0;

        /// <summary>
        /// Asks the user on the device to approve a write job: title, details, returns true if approved.
        /// </summary>
        public Func<string, string, bool> ConfirmHandler { get; set; }

        private readonly Context _context;
        private readonly ActivityCommon _activityCommon;
        private readonly object _callLock = new object();
        private readonly List<ToolDef> _toolList;
        private ProSession _currentSession;

        public McpTools(Context context, ActivityCommon activityCommon)
        {
            _context = context;
            _activityCommon = activityCommon;
            _toolList = CreateTools();
        }

        public void AbortCurrentCall()
        {
            try
            {
                _currentSession?.Abort();
            }
            catch (Exception)
            {
                // ignored
            }
        }

        public JsonArray ListTools(McpConfig config)
        {
            JsonArray tools = new JsonArray();
            foreach (ToolDef tool in _toolList)
            {
                JsonObject schema = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = tool.Properties.DeepClone(),
                };
                if (tool.Required.Length > 0)
                {
                    schema["required"] = new JsonArray(tool.Required.Select(x => (JsonNode)JsonValue.Create(x)).ToArray());
                }

                tools.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["title"] = tool.Title,
                    ["description"] = tool.Description,
                    ["inputSchema"] = schema,
                    ["annotations"] = new JsonObject
                    {
                        ["title"] = tool.Title,
                        ["readOnlyHint"] = tool.ReadOnly,
                        ["destructiveHint"] = tool.Destructive,
                        ["openWorldHint"] = false,
                    },
                });
            }

            return tools;
        }

        public CallResult Call(string name, JsonObject arguments, McpConfig config, string client)
        {
            ToolDef tool = _toolList.FirstOrDefault(x => x.Name == name);
            if (tool == null)
            {
                throw new ToolArgumentException("Unknown tool: " + name);
            }

            if (!tool.UsesAdapter)
            {
                return Run(tool, arguments, config, client);
            }

            if (!Monitor.TryEnter(_callLock, CallLockTimeoutMs))
            {
                return new CallResult { Text = "Another call is still running, retry later.", Error = true };
            }

            Android.OS.PowerManager.WakeLock wakeLock = null;
            try
            {
                Interlocked.Exchange(ref _callActive, 1);
                McpServer.NotifyStateChanged();
                // keep the CPU awake for the whole call when the screen is off
                try
                {
                    if (_context.GetSystemService(Context.PowerService) is Android.OS.PowerManager powerManager)
                    {
                        wakeLock = powerManager.NewWakeLock(Android.OS.WakeLockFlags.Partial, "DeepObd:McpCall");
                        wakeLock?.Acquire(CallLockTimeoutMs);
                    }
                }
                catch (Exception)
                {
                    wakeLock = null;
                }

                return Run(tool, arguments, config, client);
            }
            finally
            {
                try
                {
                    if (wakeLock is { IsHeld: true })
                    {
                        wakeLock.Release();
                    }
                }
                catch (Exception)
                {
                    // ignored
                }

                ProSession session = _currentSession;
                _currentSession = null;
                session?.Dispose();
                Interlocked.Exchange(ref _callActive, 0);
                Monitor.Exit(_callLock);
                McpServer.NotifyStateChanged();
            }
        }

        private CallResult Run(ToolDef tool, JsonObject arguments, McpConfig config, string client)
        {
            try
            {
                JsonNode result = tool.Handler(arguments, config, client);
                return new CallResult { Text = result.ToJsonString(McpServer.JsonOptions) };
            }
            catch (ToolArgumentException)
            {
                throw;
            }
            catch (ToolException ex)
            {
                return new CallResult { Text = ex.Message, Error = true };
            }
            catch (Exception ex)
            {
                return new CallResult { Text = ProSession.ShortError(ex), Error = true };
            }
        }

        #region helpers

        private static JsonObject Prop(string type, string description)
        {
            return new JsonObject { ["type"] = type, ["description"] = description };
        }

        private static string ArgString(JsonObject args, string name, bool required = false)
        {
            JsonNode node = args?[name];
            string value = null;
            if (node is JsonValue jsonValue)
            {
                value = jsonValue.TryGetValue(out string text) ? text : jsonValue.ToJsonString();
            }

            if (required && string.IsNullOrWhiteSpace(value))
            {
                throw new ToolArgumentException("Missing argument: " + name);
            }

            return value?.Trim();
        }

        private static bool ArgBool(JsonObject args, string name, bool defaultValue)
        {
            JsonNode node = args?[name];
            if (node is JsonValue jsonValue)
            {
                if (jsonValue.TryGetValue(out bool value))
                {
                    return value;
                }

                if (jsonValue.TryGetValue(out string text) && bool.TryParse(text, out bool parsed))
                {
                    return parsed;
                }
            }

            return defaultValue;
        }

        private static int ArgInt(JsonObject args, string name, int defaultValue, int min, int max)
        {
            JsonNode node = args?[name];
            int value = defaultValue;
            if (node is JsonValue jsonValue)
            {
                if (jsonValue.TryGetValue(out int intValue))
                {
                    value = intValue;
                }
                else if (jsonValue.TryGetValue(out double doubleValue))
                {
                    value = (int)doubleValue;
                }
                else if (jsonValue.TryGetValue(out string text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    value = parsed;
                }
            }

            return Math.Max(min, Math.Min(max, value));
        }

        private static List<string> ArgStringList(JsonObject args, string name)
        {
            JsonNode node = args?[name];
            List<string> list = new List<string>();
            switch (node)
            {
                case JsonArray array:
                    foreach (JsonNode item in array)
                    {
                        if (item is JsonValue value && value.TryGetValue(out string text) && !string.IsNullOrWhiteSpace(text))
                        {
                            list.Add(text.Trim());
                        }
                    }
                    break;

                case JsonValue jsonValue when jsonValue.TryGetValue(out string joined):
                    list.AddRange(joined.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0));
                    break;
            }

            return list;
        }

        /// <summary>
        /// After Android restarted the service the main screen has not run yet: use the stored settings.
        /// </summary>
        private ProCommon.CommSettings CurrentSettings()
        {
            ProCommon.CommSettings settings = _commSettings;
            if (settings == null)
            {
                settings = McpConfig.LoadCommSettings(_context, out ActivityCommon.ManufacturerType manufacturer);
                if (settings != null)
                {
                    ActivityCommon.SelectedManufacturer = manufacturer;
                    _commSettings = settings;
                }
            }

            return settings;
        }

        private ProCommon.CommSettings GetSettings()
        {
            ProCommon.CommSettings settings = CurrentSettings();
            if (settings == null)
            {
                throw new ToolException("Deep OBD is not ready: open the app once so that it loads the configuration.");
            }

            return settings;
        }

        private static VehicleProfile LoadProfile(ProCommon.CommSettings settings)
        {
            if (string.IsNullOrEmpty(settings.ConfigFile) || !File.Exists(settings.ConfigFile))
            {
                return null;
            }

            try
            {
                return VehicleProfile.Load(settings.ConfigFile);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Opens a session for one call, after checking that nothing else uses the adapter.
        /// </summary>
        private ProSession OpenSession(ProCommon.CommSettings settings)
        {
            if (ActivityCommon.SelectedManufacturer != ActivityCommon.ManufacturerType.Bmw)
            {
                throw new ToolException("Deep OBD is not set to BMW. The diagnostic tools support BMW vehicles only.");
            }

            if (ActivityCommon.CommActive)
            {
                throw new ToolException("Live data is connected in Deep OBD. Ask the user to disconnect live data in the app, then retry.");
            }

            if (ProSession.OpenCount > 0)
            {
                throw new ToolException("A diagnostic screen of Deep OBD uses the adapter. Ask the user to close it (back to the dashboard), then retry.");
            }

            ProSession session = new ProSession(_activityCommon, settings);
            if (!session.IsInterfaceSelected)
            {
                session.Dispose();
                throw new ToolException("No adapter is selected in Deep OBD.");
            }

            if (!_activityCommon.IsInterfaceAvailable(settings.SimulationDir, true))
            {
                session.Dispose();
                throw new ToolException(settings.Interface == ActivityCommon.InterfaceType.Ftdi
                    ? "The USB adapter is not plugged in (or the USB permission was not granted)."
                    : "The adapter is not available (Bluetooth off or network not connected).");
            }

            _currentSession = session;
            return session;
        }

        private static EcuTarget ResolveEcu(string ecu, VehicleProfile profile, ProCommon.CommSettings settings)
        {
            if (string.IsNullOrWhiteSpace(ecu))
            {
                throw new ToolArgumentException("Missing argument: ecu");
            }

            string name = ecu.Trim();
            if (profile != null)
            {
                foreach (VehicleProfile.EcuEntry entry in profile.EcuList)
                {
                    if (string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ProCommon.StripEcuPrefix(entry.Name), name, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(entry.Sgbd, name, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(entry.GroupSgbd, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return new EcuTarget { Name = entry.Name, Sgbd = entry.Sgbd, Group = entry.GroupSgbd };
                    }
                }
            }

            // any SGBD of the ECU directory
            string fileName = Path.GetFileName(name);
            if (!string.IsNullOrEmpty(settings.EcuDir) && fileName == name &&
                (File.Exists(Path.Combine(settings.EcuDir, fileName.ToLowerInvariant() + ".prg")) ||
                 File.Exists(Path.Combine(settings.EcuDir, fileName.ToLowerInvariant() + ".grp"))))
            {
                return new EcuTarget { Name = name, Sgbd = name.ToLowerInvariant() };
            }

            throw new ToolException(string.Format(CultureInfo.InvariantCulture, "Unknown control unit '{0}'. Use list_ecus for the names of this vehicle or give an SGBD file name.", name));
        }

        private static List<Dictionary<string, EdiabasNet.ResultData>> DataSets(List<Dictionary<string, EdiabasNet.ResultData>> resultSets)
        {
            // set 0 holds the system results
            return resultSets == null ? new List<Dictionary<string, EdiabasNet.ResultData>>() : resultSets.Skip(1).ToList();
        }

        private static JsonNode ValueToJson(EdiabasNet.ResultData resultData)
        {
            switch (resultData.OpData)
            {
                case string text:
                    return JsonValue.Create(text.Trim());

                case long longValue:
                    return JsonValue.Create(longValue);

                case double doubleValue:
                    return double.IsFinite(doubleValue) ? JsonValue.Create(Math.Round(doubleValue, 6)) : JsonValue.Create(doubleValue.ToString(CultureInfo.InvariantCulture));

                case byte[] data:
                    if (data.Length > MaxBinaryBytes)
                    {
                        return JsonValue.Create(string.Format(CultureInfo.InvariantCulture, "<{0} bytes>", data.Length));
                    }

                    return JsonValue.Create(BitConverter.ToString(data).Replace("-", " "));
            }

            return resultData.OpData == null ? null : JsonValue.Create(resultData.OpData.ToString());
        }

        private static JsonObject SetToJson(Dictionary<string, EdiabasNet.ResultData> resultSet, ICollection<string> filter)
        {
            JsonObject obj = new JsonObject();
            foreach (KeyValuePair<string, EdiabasNet.ResultData> entry in resultSet.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                if (filter != null && filter.Count > 0 && !filter.Contains(entry.Key) && entry.Key != "JOB_STATUS")
                {
                    continue;
                }

                obj[entry.Key] = ValueToJson(entry.Value);
            }

            return obj;
        }

        private static JsonArray SetsToJson(List<Dictionary<string, EdiabasNet.ResultData>> resultSets, ICollection<string> filter = null)
        {
            JsonArray array = new JsonArray();
            foreach (Dictionary<string, EdiabasNet.ResultData> resultSet in DataSets(resultSets))
            {
                array.Add(SetToJson(resultSet, filter));
            }

            return array;
        }

        private bool Confirm(McpConfig config, string title, string details, string client)
        {
            if (!config.AllowWrites)
            {
                throw new ToolException("Write jobs are turned off in Deep OBD. The user can allow them on the AI assistant (MCP) screen of the app.");
            }

            Func<string, string, bool> handler = ConfirmHandler;
            if (handler == null)
            {
                throw new ToolException("The approval on the device is not available.");
            }

            string text = details;
            if (!string.IsNullOrEmpty(client))
            {
                text += "\n\nRequested by " + client;
            }

            McpServer.AddLog(client, "Waiting for approval: " + title);
            bool approved = handler(title, text);
            McpServer.AddLog(client, approved ? "Approved: " + title : "Denied: " + title, !approved);
            if (!approved)
            {
                throw new ToolException("The user did not approve this write job on the device.");
            }

            return true;
        }

        #endregion

        private List<ToolDef> CreateTools()
        {
            List<ToolDef> tools = new List<ToolDef>();

            tools.Add(new ToolDef
            {
                Name = "get_status",
                Title = "Status",
                Description = "State of Deep OBD: selected adapter and whether it is available, live data connection, configured vehicle (VIN, series, engine), " +
                              "values of the last scan stored in the app and whether write jobs are allowed. Does not use the adapter.",
                UsesAdapter = false,
                Handler = GetStatus,
            });

            tools.Add(new ToolDef
            {
                Name = "list_ecus",
                Title = "List control units",
                Description = "Control units (ECUs) of the configured vehicle with their SGBD names. Use the name or SGBD as 'ecu' argument of the other tools.",
                UsesAdapter = false,
                Handler = ListEcus,
            });

            JsonObject faultProps = new JsonObject
            {
                ["ecu"] = Prop("string", "Control unit name or SGBD (from list_ecus). Omit to read all control units of the vehicle."),
                ["details"] = Prop("boolean", "Also read FS_LESEN_DETAIL for each fault (frequency, mileage, environment conditions). Default true."),
            };
            tools.Add(new ToolDef
            {
                Name = "read_faults",
                Title = "Read fault memory",
                Description = "Reads the fault memory (FS_LESEN) of one or all control units with the raw EDIABAS results. " +
                              "F_ORT_NR is the fault code, F_ORT_TEXT the text, F_VORHANDEN_TEXT whether it is present now, F_UW_* environment conditions. " +
                              "Reading all control units takes about a minute.",
                Properties = faultProps,
                Handler = ReadFaults,
            });

            tools.Add(new ToolDef
            {
                Name = "read_vehicle_data",
                Title = "Read vehicle data",
                Description = "Reads mileage, battery voltage and oil service (remaining distance and due date) from the control units.",
                Handler = ReadVehicleData,
            });

            tools.Add(new ToolDef
            {
                Name = "list_jobs",
                Title = "List jobs",
                Description = "Jobs of the SGBD of a control unit with their first comment line and whether Deep OBD treats them as read only. " +
                              "STATUS_* jobs read live values, IDENT reads the identification.",
                Properties = new JsonObject
                {
                    ["ecu"] = Prop("string", "Control unit name or SGBD."),
                    ["filter"] = Prop("string", "Only jobs whose name contains this text (case insensitive), e.g. STATUS."),
                },
                Required = new[] { "ecu" },
                Handler = ListJobs,
            });

            tools.Add(new ToolDef
            {
                Name = "describe_job",
                Title = "Describe job",
                Description = "Comments, arguments and results of a job of a control unit.",
                Properties = new JsonObject
                {
                    ["ecu"] = Prop("string", "Control unit name or SGBD."),
                    ["job"] = Prop("string", "Job name."),
                },
                Required = new[] { "ecu", "job" },
                Handler = DescribeJob,
            });

            tools.Add(new ToolDef
            {
                Name = "run_job",
                Title = "Run job",
                Description = "Runs an EDIABAS job of a control unit and returns its result sets. Read jobs (STATUS_*, IDENT, *_LESEN) run directly. " +
                              "Any other job may change the vehicle: it only runs if the user allowed write jobs in the app and approves it on the phone.",
                Properties = new JsonObject
                {
                    ["ecu"] = Prop("string", "Control unit name or SGBD."),
                    ["job"] = Prop("string", "Job name."),
                    ["args"] = Prop("string", "Job arguments separated by semicolons, as described by describe_job. Optional."),
                    ["results"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Only return these result names. Optional.",
                    },
                },
                Required = new[] { "ecu", "job" },
                ReadOnly = false,
                Destructive = true,
                Handler = RunJob,
            });

            tools.Add(new ToolDef
            {
                Name = "monitor_job",
                Title = "Monitor values",
                Description = "Runs a read job repeatedly and returns the values over time, e.g. to watch engine speed, lambda, fuel trims or temperatures " +
                              "while the user does something with the vehicle. Only read jobs.",
                Properties = new JsonObject
                {
                    ["ecu"] = Prop("string", "Control unit name or SGBD."),
                    ["job"] = Prop("string", "Read job name, e.g. a STATUS_* job."),
                    ["args"] = Prop("string", "Job arguments separated by semicolons. Optional."),
                    ["results"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Only return these result names (recommended). Optional.",
                    },
                    ["count"] = Prop("integer", "Number of samples, 1 to 300. Default 10."),
                    ["interval_ms"] = Prop("integer", "Pause between samples in milliseconds, 0 to 10000. Default 500."),
                },
                Required = new[] { "ecu", "job" },
                Handler = MonitorJob,
            });

            tools.Add(new ToolDef
            {
                Name = "list_service_functions",
                Title = "List service functions",
                Description = "Service procedures (BMW ISTA) that apply to this vehicle, per control unit, with the jobs each procedure runs and whether it only reads.",
                Properties = new JsonObject
                {
                    ["ecu"] = Prop("string", "Only procedures of this control unit. Optional."),
                },
                UsesAdapter = false,
                Handler = ListServiceFunctions,
            });

            tools.Add(new ToolDef
            {
                Name = "clear_faults",
                Title = "Clear fault memory",
                Description = "Clears the fault memory (FS_LOESCHEN) of one or all control units. Faults that are still present come back. " +
                              "Requires write jobs to be allowed in the app and an approval on the phone.",
                Properties = new JsonObject
                {
                    ["ecu"] = Prop("string", "Control unit name or SGBD. Omit to clear all control units of the vehicle."),
                },
                ReadOnly = false,
                Destructive = true,
                Handler = ClearFaults,
            });

            return tools;
        }

        #region tools

        private JsonNode GetStatus(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = CurrentSettings();
            JsonObject status = new JsonObject
            {
                ["manufacturer"] = ActivityCommon.SelectedManufacturer.ToString(),
                ["live_data_connected"] = ActivityCommon.CommActive,
                ["screen_uses_adapter"] = ProSession.OpenCount > 0 && !CallActive,
                ["write_jobs_allowed"] = config.AllowWrites,
            };

            if (settings == null)
            {
                status["ready"] = false;
                status["message"] = "Open Deep OBD once so that it loads the configuration.";
                return status;
            }

            status["ready"] = true;
            status["adapter"] = ProCommon.InterfaceDisplayName(settings.Interface);
            bool available = false;
            try
            {
                SelectInterface(settings);
                available = _activityCommon.IsInterfaceAvailable(settings.SimulationDir, true);
            }
            catch (Exception)
            {
                // ignored
            }

            status["adapter_available"] = available;
            status["configuration"] = string.IsNullOrEmpty(settings.ConfigFile) ? null : Path.GetFileName(settings.ConfigFile);

            VehicleProfile profile = LoadProfile(settings);
            if (profile != null)
            {
                status["vehicle"] = new JsonObject
                {
                    ["title"] = profile.Title,
                    ["subtitle"] = profile.SubTitle,
                    ["vin"] = profile.Vin,
                    ["series"] = profile.Series,
                    ["engine"] = profile.Motor,
                    ["type_key"] = profile.TypeKey,
                    ["transmission"] = profile.Transmission,
                    ["construction_year"] = profile.ConstructYear,
                    ["brand"] = profile.Brand,
                    ["control_units"] = profile.EcuList.Count,
                };

                string configFile = settings.ConfigFile;
                JsonObject stored = new JsonObject
                {
                    ["mileage"] = ProStore.GetString(_context, configFile, ProStore.KeyMileage),
                    ["battery"] = ProStore.GetString(_context, configFile, ProStore.KeyBattery),
                    ["oil_service"] = ProStore.GetString(_context, configFile, ProStore.KeyOilService),
                    ["scan_faults"] = ProStore.GetString(_context, configFile, ProStore.KeyScanFaults),
                };
                string scanTicks = ProStore.GetString(_context, configFile, ProStore.KeyScanTime);
                if (long.TryParse(scanTicks, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks) && ticks > 0)
                {
                    stored["scan_time"] = new DateTime(ticks).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                }

                status["last_scan"] = stored;
            }
            else
            {
                status["vehicle"] = null;
                status["message"] = "No vehicle configuration is selected in Deep OBD.";
            }

            return status;
        }

        /// <summary>
        /// Selects the adapter of the settings in the shared ActivityCommon, e.g. for an availability check.
        /// </summary>
        private void SelectInterface(ProCommon.CommSettings settings)
        {
            _activityCommon.SelectedInterface = settings.Interface;
            _activityCommon.SelectedEnetIp = settings.EnetIp;
            _activityCommon.SelectedElmWifiIp = settings.ElmWifiIp;
            _activityCommon.SelectedDeepObdWifiIp = settings.DeepObdWifiIp;
        }

        private JsonNode ListEcus(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = GetSettings();
            VehicleProfile profile = LoadProfile(settings) ?? throw new ToolException("No vehicle configuration is selected in Deep OBD.");
            JsonArray ecus = new JsonArray();
            foreach (VehicleProfile.EcuEntry entry in profile.EcuList)
            {
                ecus.Add(new JsonObject
                {
                    ["name"] = entry.Name,
                    ["sgbd"] = entry.Sgbd,
                    ["group"] = entry.GroupSgbd,
                });
            }

            return new JsonObject
            {
                ["vehicle"] = profile.Title,
                ["vin"] = profile.Vin,
                ["control_units"] = ecus,
            };
        }

        private JsonNode ReadFaults(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = GetSettings();
            VehicleProfile profile = LoadProfile(settings);
            string ecu = ArgString(args, "ecu");
            bool details = ArgBool(args, "details", true);
            List<EcuTarget> targets;
            if (!string.IsNullOrEmpty(ecu))
            {
                targets = new List<EcuTarget> { ResolveEcu(ecu, profile, settings) };
            }
            else
            {
                if (profile == null || !profile.HasEcus)
                {
                    throw new ToolException("No vehicle configuration with control units is selected in Deep OBD.");
                }

                targets = profile.EcuList.Select(x => new EcuTarget { Name = x.Name, Sgbd = x.Sgbd, Group = x.GroupSgbd }).ToList();
            }

            ProSession session = OpenSession(settings);
            JsonArray modules = new JsonArray();
            int faultCount = 0;
            int noResponse = 0;
            foreach (EcuTarget target in targets)
            {
                JsonObject module = new JsonObject
                {
                    ["ecu"] = target.Name,
                    ["sgbd"] = target.Sgbd,
                };
                try
                {
                    List<Dictionary<string, EdiabasNet.ResultData>> results = session.RunJob(target.Sgbd, "FS_LESEN", string.Empty);
                    if (!ProSession.IsJobOk(results))
                    {
                        module["status"] = "no_response";
                        module["error"] = ProSession.JobStatus(results);
                        noResponse++;
                        modules.Add(module);
                        continue;
                    }

                    JsonArray faults = new JsonArray();
                    bool hasDetail = details && DataSets(results).Any(x => x.ContainsKey("F_ORT_NR")) && session.HasJob(target.Sgbd, "FS_LESEN_DETAIL");
                    foreach (Dictionary<string, EdiabasNet.ResultData> resultSet in DataSets(results))
                    {
                        long? code = ProSession.GetLong(resultSet, "F_ORT_NR");
                        if (code == null)
                        {
                            continue;
                        }

                        JsonObject fault = new JsonObject
                        {
                            ["code"] = string.Format(CultureInfo.InvariantCulture, "{0:X04}", code.Value),
                            ["text"] = ProSession.GetString(resultSet, "F_ORT_TEXT"),
                            ["present"] = ProSession.GetString(resultSet, "F_VORHANDEN_TEXT"),
                            ["results"] = SetToJson(resultSet, null),
                        };

                        if (hasDetail)
                        {
                            try
                            {
                                string detailArgs = string.Format(CultureInfo.InvariantCulture, "0x{0:X02}", code.Value);
                                List<Dictionary<string, EdiabasNet.ResultData>> detailResults = session.RunJob(target.Sgbd, "FS_LESEN_DETAIL", detailArgs);
                                if (ProSession.IsJobOk(detailResults))
                                {
                                    fault["details"] = SetsToJson(detailResults);
                                }
                            }
                            catch (Exception ex)
                            {
                                fault["details_error"] = ProSession.ShortError(ex);
                            }
                        }

                        faults.Add(fault);
                    }

                    faultCount += faults.Count;
                    module["status"] = faults.Count > 0 ? "faults" : "ok";
                    module["faults"] = faults;
                }
                catch (OperationCanceledException)
                {
                    throw new ToolException("Stopped on the device after " + modules.Count.ToString(CultureInfo.InvariantCulture) + " of " +
                                            targets.Count.ToString(CultureInfo.InvariantCulture) + " control units.");
                }
                catch (Exception ex)
                {
                    module["status"] = "no_response";
                    module["error"] = ProSession.ShortError(ex);
                    noResponse++;
                }

                modules.Add(module);
            }

            if (string.IsNullOrEmpty(ecu) && profile != null && !string.IsNullOrEmpty(settings.ConfigFile) && noResponse < targets.Count)
            {   // keep the dashboard in step with a complete scan
                ProStore.SetString(_context, settings.ConfigFile, ProStore.KeyScanTime, DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture));
                ProStore.SetString(_context, settings.ConfigFile, ProStore.KeyScanModules, targets.Count.ToString(CultureInfo.InvariantCulture));
                ProStore.SetString(_context, settings.ConfigFile, ProStore.KeyScanFaults, faultCount.ToString(CultureInfo.InvariantCulture));
                ProStore.SetString(_context, settings.ConfigFile, ProStore.KeyScanFaultModules,
                    modules.Count(x => x?["status"]?.GetValue<string>() == "faults").ToString(CultureInfo.InvariantCulture));
            }

            return new JsonObject
            {
                ["vehicle"] = profile?.Title,
                ["modules"] = targets.Count,
                ["faults"] = faultCount,
                ["no_response"] = noResponse,
                ["results"] = modules,
            };
        }

        private JsonNode ReadVehicleData(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = GetSettings();
            VehicleProfile profile = LoadProfile(settings) ?? throw new ToolException("No vehicle configuration is selected in Deep OBD.");
            ProSession session = OpenSession(settings);
            ProVehicleData vehicleData = new ProVehicleData(session, profile);
            vehicleData.ReadAll();
            vehicleData.WriteLog(settings.AppDataDir);

            string configFile = settings.ConfigFile;
            if (!string.IsNullOrEmpty(vehicleData.Mileage))
            {
                ProStore.SetString(_context, configFile, ProStore.KeyMileage, vehicleData.Mileage);
            }

            if (!string.IsNullOrEmpty(vehicleData.Battery))
            {
                ProStore.SetString(_context, configFile, ProStore.KeyBattery, vehicleData.Battery);
            }

            if (!string.IsNullOrEmpty(vehicleData.OilService))
            {
                ProStore.SetString(_context, configFile, ProStore.KeyOilService, vehicleData.OilService);
            }

            double? adapterVoltage = session.AdapterVoltage;
            return new JsonObject
            {
                ["vehicle"] = profile.Title,
                ["mileage"] = vehicleData.Mileage,
                ["battery"] = vehicleData.Battery,
                ["oil_service"] = vehicleData.OilService,
                ["adapter_voltage"] = adapterVoltage.HasValue && adapterVoltage.Value > 0 ? Math.Round(adapterVoltage.Value, 2) : null,
            };
        }

        private static List<string> CommentLines(List<Dictionary<string, EdiabasNet.ResultData>> resultSets, string prefix)
        {
            List<string> lines = new List<string>();
            List<Dictionary<string, EdiabasNet.ResultData>> dataSets = DataSets(resultSets);
            if (dataSets.Count == 0)
            {
                return lines;
            }

            for (int i = 0; ; i++)
            {
                string line = ProSession.GetString(dataSets[0], prefix + i.ToString(CultureInfo.InvariantCulture));
                if (line == null)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    lines.Add(line.Trim());
                }
            }

            return lines;
        }

        private JsonNode ListJobs(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = GetSettings();
            EcuTarget target = ResolveEcu(ArgString(args, "ecu", true), LoadProfile(settings), settings);
            string filter = ArgString(args, "filter");
            ProSession session = OpenSession(settings);
            List<Dictionary<string, EdiabasNet.ResultData>> jobSets = session.RunVirtualJob(target.Sgbd, "_JOBS", "ALL", out string variant);
            List<string> jobNames = DataSets(jobSets)
                .Select(x => ProSession.GetString(x, "JOBNAME"))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(x => string.IsNullOrEmpty(filter) || x.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            JsonArray jobs = new JsonArray();
            foreach (string job in jobNames)
            {
                string comment = null;
                try
                {
                    comment = CommentLines(session.RunVirtualJob(target.Sgbd, "_JOBCOMMENTS", job, out _), "JOBCOMMENT").FirstOrDefault();
                }
                catch (Exception)
                {
                    // ignored
                }

                jobs.Add(new JsonObject
                {
                    ["name"] = job,
                    ["comment"] = comment,
                    ["read_only"] = ProServiceCatalog.IsReadOnlyJob(job),
                });
            }

            return new JsonObject
            {
                ["ecu"] = target.Name,
                ["sgbd"] = target.Sgbd,
                ["variant"] = variant,
                ["count"] = jobs.Count,
                ["jobs"] = jobs,
            };
        }

        private static JsonArray ArgOrResultInfo(List<Dictionary<string, EdiabasNet.ResultData>> resultSets, string nameKey, string typeKey, string commentPrefix)
        {
            JsonArray array = new JsonArray();
            foreach (Dictionary<string, EdiabasNet.ResultData> resultSet in DataSets(resultSets))
            {
                string name = ProSession.GetString(resultSet, nameKey);
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                List<string> comments = new List<string>();
                for (int i = 0; ; i++)
                {
                    string line = ProSession.GetString(resultSet, commentPrefix + i.ToString(CultureInfo.InvariantCulture));
                    if (line == null)
                    {
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        comments.Add(line.Trim());
                    }
                }

                array.Add(new JsonObject
                {
                    ["name"] = name,
                    ["type"] = ProSession.GetString(resultSet, typeKey),
                    ["comment"] = string.Join(" ", comments),
                });
            }

            return array;
        }

        private JsonNode DescribeJob(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = GetSettings();
            EcuTarget target = ResolveEcu(ArgString(args, "ecu", true), LoadProfile(settings), settings);
            string job = ArgString(args, "job", true);
            ProSession session = OpenSession(settings);
            // _JOBS also lists the jobs that the variant takes over from its base SGBD
            List<Dictionary<string, EdiabasNet.ResultData>> jobSets = session.RunVirtualJob(target.Sgbd, "_JOBS", "ALL", out string variant);
            bool exists = DataSets(jobSets).Any(x => string.Equals(ProSession.GetString(x, "JOBNAME"), job, StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                throw new ToolException(string.Format(CultureInfo.InvariantCulture, "{0} does not have the job {1}. Use list_jobs.", variant, job));
            }

            List<string> comments = CommentLines(session.RunVirtualJob(target.Sgbd, "_JOBCOMMENTS", job, out _), "JOBCOMMENT");
            JsonArray arguments = ArgOrResultInfo(session.RunVirtualJob(target.Sgbd, "_ARGUMENTS", job, out _), "ARG", "ARGTYPE", "ARGCOMMENT");
            JsonArray results = ArgOrResultInfo(session.RunVirtualJob(target.Sgbd, "_RESULTS", job, out _), "RESULT", "RESULTTYPE", "RESULTCOMMENT");
            return new JsonObject
            {
                ["ecu"] = target.Name,
                ["variant"] = variant,
                ["job"] = job.ToUpperInvariant(),
                ["read_only"] = ProServiceCatalog.IsReadOnlyJob(job),
                ["comment"] = string.Join("\n", comments),
                ["arguments"] = arguments,
                ["results"] = results,
            };
        }

        private JsonNode RunJob(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = GetSettings();
            EcuTarget target = ResolveEcu(ArgString(args, "ecu", true), LoadProfile(settings), settings);
            string job = ArgString(args, "job", true);
            string jobArgs = ArgString(args, "args") ?? string.Empty;
            HashSet<string> filter = new HashSet<string>(ArgStringList(args, "results"), StringComparer.OrdinalIgnoreCase);
            bool readOnly = ProServiceCatalog.IsReadOnlyJob(job);
            if (!readOnly)
            {   // ask before the adapter is opened, the approval can take a while
                Confirm(config, "Run " + job.ToUpperInvariant(),
                    string.Format(CultureInfo.InvariantCulture, "Control unit: {0} ({1})\nJob: {2}\nArguments: {3}\n\nThis job may change the vehicle.",
                        target.Name, target.Sgbd, job.ToUpperInvariant(), string.IsNullOrEmpty(jobArgs) ? "-" : jobArgs), client);
            }

            ProSession session = OpenSession(settings);
            List<Dictionary<string, EdiabasNet.ResultData>> results = session.RunJob(target.Sgbd, job, jobArgs);
            if (!readOnly)
            {
                McpServer.AddLog(client, string.Format(CultureInfo.InvariantCulture, "{0} {1}: {2}", target.Sgbd, job, ProSession.JobStatus(results) ?? "-"));
            }

            return new JsonObject
            {
                ["ecu"] = target.Name,
                ["variant"] = session.ResolveVariant(target.Sgbd),
                ["job"] = job.ToUpperInvariant(),
                ["job_status"] = ProSession.JobStatus(results),
                ["result_sets"] = SetsToJson(results, filter),
            };
        }

        private JsonNode MonitorJob(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = GetSettings();
            EcuTarget target = ResolveEcu(ArgString(args, "ecu", true), LoadProfile(settings), settings);
            string job = ArgString(args, "job", true);
            if (!ProServiceCatalog.IsReadOnlyJob(job))
            {
                throw new ToolException("monitor_job only runs read jobs (STATUS_*, IDENT, *_LESEN).");
            }

            string jobArgs = ArgString(args, "args") ?? string.Empty;
            HashSet<string> filter = new HashSet<string>(ArgStringList(args, "results"), StringComparer.OrdinalIgnoreCase);
            int count = ArgInt(args, "count", 10, 1, MaxMonitorSamples);
            int interval = ArgInt(args, "interval_ms", 500, 0, 10000);
            ProSession session = OpenSession(settings);
            JsonArray samples = new JsonArray();
            Stopwatch stopwatch = Stopwatch.StartNew();
            string lastStatus = null;
            for (int i = 0; i < count; i++)
            {
                if (stopwatch.ElapsedMilliseconds > MaxMonitorDurationMs)
                {
                    break;
                }

                long time = stopwatch.ElapsedMilliseconds;
                List<Dictionary<string, EdiabasNet.ResultData>> results = session.RunJob(target.Sgbd, job, jobArgs);
                lastStatus = ProSession.JobStatus(results);
                JsonObject values = new JsonObject();
                foreach (Dictionary<string, EdiabasNet.ResultData> resultSet in DataSets(results))
                {
                    foreach (KeyValuePair<string, JsonNode> entry in SetToJson(resultSet, filter).ToList())
                    {
                        if (entry.Key == "JOB_STATUS")
                        {
                            continue;
                        }

                        values[entry.Key] = entry.Value?.DeepClone();
                    }
                }

                samples.Add(new JsonObject { ["t_ms"] = time, ["values"] = values });
                if (i + 1 < count && interval > 0)
                {
                    Thread.Sleep(interval);
                }
            }

            return new JsonObject
            {
                ["ecu"] = target.Name,
                ["job"] = job.ToUpperInvariant(),
                ["job_status"] = lastStatus,
                ["samples"] = samples,
            };
        }

        private JsonNode ListServiceFunctions(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = GetSettings();
            VehicleProfile profile = LoadProfile(settings) ?? throw new ToolException("No vehicle configuration is selected in Deep OBD.");
            if (string.IsNullOrEmpty(settings.BmwDir) || !Directory.Exists(settings.BmwDir))
            {
                throw new ToolException("The BMW database of Deep OBD is not available (extract the ECU files in the app).");
            }

            string ecu = ArgString(args, "ecu");
            EcuTarget target = string.IsNullOrEmpty(ecu) ? null : ResolveEcu(ecu, profile, settings);
            string language = LocaleUtils.GetCurrentLanguageStatic(false, _context);
            List<ProIstaFunctions.IstaFunction> functions = ProIstaFunctions.Load(settings.BmwDir, profile, language);
            JsonArray list = new JsonArray();
            foreach (ProIstaFunctions.IstaFunction function in functions)
            {
                if (target != null && function.Ecu != null &&
                    !string.Equals(function.Ecu.Name, target.Name, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(function.Ecu.Sgbd, target.Sgbd, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                list.Add(new JsonObject
                {
                    ["title"] = function.Title,
                    ["category"] = function.Category,
                    ["ecu"] = function.Ecu?.Name,
                    ["sgbd"] = function.Sgbd,
                    ["read_only"] = function.ReadOnly,
                    ["jobs"] = new JsonArray(function.JobList.Select(x => (JsonNode)JsonValue.Create(x)).ToArray()),
                });
            }

            return new JsonObject
            {
                ["vehicle"] = profile.Title,
                ["count"] = list.Count,
                ["note"] = "Jobs are 'JOB#ARGS#RESULTS'. Run the steps with run_job in this order; write steps need an approval on the phone.",
                ["functions"] = list,
            };
        }

        private JsonNode ClearFaults(JsonObject args, McpConfig config, string client)
        {
            ProCommon.CommSettings settings = GetSettings();
            VehicleProfile profile = LoadProfile(settings);
            string ecu = ArgString(args, "ecu");
            List<EcuTarget> targets;
            if (!string.IsNullOrEmpty(ecu))
            {
                targets = new List<EcuTarget> { ResolveEcu(ecu, profile, settings) };
            }
            else
            {
                if (profile == null || !profile.HasEcus)
                {
                    throw new ToolException("No vehicle configuration with control units is selected in Deep OBD.");
                }

                targets = profile.EcuList.Select(x => new EcuTarget { Name = x.Name, Sgbd = x.Sgbd, Group = x.GroupSgbd }).ToList();
            }

            Confirm(config, "Clear fault memory",
                string.Format(CultureInfo.InvariantCulture, "Clear the fault memory of {0}?\n\nFaults that are still present come back.",
                    targets.Count == 1 ? targets[0].Name : targets.Count.ToString(CultureInfo.InvariantCulture) + " control units"), client);

            ProSession session = OpenSession(settings);
            JsonArray results = new JsonArray();
            foreach (EcuTarget target in targets)
            {
                JsonObject entry = new JsonObject { ["ecu"] = target.Name };
                try
                {
                    List<Dictionary<string, EdiabasNet.ResultData>> jobResults = session.RunJob(target.Sgbd, "FS_LOESCHEN", string.Empty);
                    entry["job_status"] = ProSession.JobStatus(jobResults);
                }
                catch (OperationCanceledException)
                {   // never go on clearing after a stop
                    McpServer.AddLog(client, "Clearing stopped after " + results.Count.ToString(CultureInfo.InvariantCulture) + " control unit(s)", true);
                    throw new ToolException("Stopped on the device. Cleared before the stop: " +
                                            (results.Count == 0 ? "none" : string.Join(", ", results.Select(x => x?["ecu"]?.GetValue<string>()))) + ".");
                }
                catch (Exception ex)
                {
                    entry["error"] = ProSession.ShortError(ex);
                }

                results.Add(entry);
            }

            McpServer.AddLog(client, "Cleared fault memory of " + targets.Count.ToString(CultureInfo.InvariantCulture) + " control unit(s)");
            return new JsonObject { ["results"] = results };
        }

        #endregion
    }
}
