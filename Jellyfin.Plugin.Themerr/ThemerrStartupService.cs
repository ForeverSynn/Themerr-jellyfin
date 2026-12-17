using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Themerr.Configuration;
using Jellyfin.Plugin.Themerr.ScheduledTasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Themerr
{
    /// <summary>
    /// Starts Themerr database initialization when Jellyfin loads the plugin.
    /// </summary>
    public class ThemerrStartupService : IHostedService
    {
        private readonly ITaskManager _taskManager;
        private readonly ThemerrManager _themerrManager;
        private readonly ILogger<ThemerrStartupService> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="ThemerrStartupService"/> class.
        /// </summary>
        /// <param name="applicationPaths">The application paths.</param>
        /// <param name="libraryManager">The library manager.</param>
        /// <param name="loggerFactory">The logger factory.</param>
        /// <param name="taskManager">The task manager.</param>
        public ThemerrStartupService(
            IApplicationPaths applicationPaths,
            ILibraryManager libraryManager,
            ILoggerFactory loggerFactory,
            ITaskManager taskManager)
        {
            _taskManager = taskManager;
            _logger = loggerFactory.CreateLogger<ThemerrStartupService>();
            _themerrManager = new ThemerrManager(
                applicationPaths,
                libraryManager,
                loggerFactory.CreateLogger<ThemerrManager>());
        }

        /// <inheritdoc />
        /// <param name="cancellationToken">A token that can cancel startup.</param>
        /// <returns>A task that represents the startup operation.</returns>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _logger.LogWarning(
                "Themerr-jellyfin is archived and has been replaced by LizardByte/Themerr. " +
                "Please migrate to https://github.com/LizardByte/Themerr.");

            _themerrManager.StartInitialMigrationUpdate();

            var plugin = ThemerrPlugin.Instance;
            if (plugin != null)
            {
                plugin.ConfigurationChanged += OnPluginConfigurationChanged;
                if (plugin.Configuration != null)
                {
                    UpdateTaskTrigger(plugin.Configuration);
                }
            }

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        /// <param name="cancellationToken">A token that can cancel shutdown.</param>
        /// <returns>A task that represents the shutdown operation.</returns>
        public Task StopAsync(CancellationToken cancellationToken)
        {
            var plugin = ThemerrPlugin.Instance;
            if (plugin != null)
            {
                plugin.ConfigurationChanged -= OnPluginConfigurationChanged;
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Jellyfin stores one trigger list for the task. The first interval trigger is the Themerr-managed one:
        /// it is updated in place (keeping its position and max run time). Every other trigger the user added
        /// in the scheduled tasks UI is kept. When there is no interval trigger, the managed one is added first.
        /// </summary>
        /// <param name="existing">The task's current triggers.</param>
        /// <param name="updateInterval">The configured update interval, in minutes.</param>
        /// <returns>The new trigger list.</returns>
        internal static TaskTriggerInfo[] MergeTriggers(IReadOnlyList<TaskTriggerInfo> existing, int updateInterval)
        {
            var managed = ThemerrTasks.GetTriggers(updateInterval)[0];
            var triggers = (existing ?? Array.Empty<TaskTriggerInfo>()).ToList();
            var index = triggers.FindIndex(trigger => trigger?.Type == TaskTriggerInfoType.IntervalTrigger);
            if (index < 0)
            {
                triggers.Insert(0, managed);
            }
            else
            {
                managed.MaxRuntimeTicks = triggers[index].MaxRuntimeTicks;
                triggers[index] = managed;
            }

            return triggers.ToArray();
        }

        private void OnPluginConfigurationChanged(object sender, BasePluginConfiguration configuration)
        {
            if (configuration is PluginConfiguration pluginConfiguration)
            {
                UpdateTaskTrigger(pluginConfiguration);
            }
        }

        private void UpdateTaskTrigger(PluginConfiguration configuration)
        {
            var task = _taskManager.ScheduledTasks.FirstOrDefault(task => task.ScheduledTask is ThemerrTasks);
            if (task != null)
            {
                task.Triggers = MergeTriggers(task.Triggers, configuration.UpdateInterval);
                task.ReloadTriggerEvents();
            }
        }
    }
}
