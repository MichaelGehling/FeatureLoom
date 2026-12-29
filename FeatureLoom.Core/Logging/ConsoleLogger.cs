using FeatureLoom.Helpers;
using FeatureLoom.MessageFlow;
using FeatureLoom.Storages;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace FeatureLoom.Logging
{
    /// <summary>
    /// A message sink that writes <see cref="LogMessage"/>s up to <see cref="Config.loglevel"/> to the console, colored by level.
    /// ERROR and CRITICAL messages go to the standard error stream unless <see cref="Config.useErrorStream"/> is false.
    /// Other message types are written via <see cref="object.ToString"/> to the standard output stream.
    /// The <see cref="LogService"/> connects a default instance to its queued (asynchronous) log source.
    /// </summary>
    public class ConsoleLogger : IMessageSink
    {
        private StringBuilder stringBuilder = new StringBuilder();
        private MicroLock stringBuilderLock = new MicroLock();

        /// <summary>
        /// Configuration of the <see cref="ConsoleLogger"/>. As a <see cref="Configuration"/> it can be loaded from and updated via storage.
        /// </summary>
        public class Config : Configuration
        {
            /// <summary>Composite format of a line; see <see cref="LogMessage.defaultFormat"/> for the placeholders.</summary>
            public string format = "| {0} | thrd{3} | {1} | {4} | {7} | {2}| {8} |";
            /// <summary>Format of the time stamp.</summary>
            public string timeStampFormat = "HH:mm:ss.ffff";
            /// <summary>Least important level that is still written.</summary>
            public Loglevel loglevel = Loglevel.WARNING;
            /// <summary>Foreground color per level; levels without an entry use the current console color.</summary>
            public Dictionary<Loglevel, ConsoleColor> loglevelColors = new Dictionary<Loglevel, ConsoleColor>() 
            {
                [Loglevel.IMPORTANT] = ConsoleColor.Cyan,
                [Loglevel.CRITICAL] = ConsoleColor.DarkRed,
                [Loglevel.ERROR] = ConsoleColor.Red,
                [Loglevel.WARNING] = ConsoleColor.Yellow,
                [Loglevel.INFO] = ConsoleColor.White,
                [Loglevel.DEBUG] = ConsoleColor.Gray,
                [Loglevel.TRACE] = ConsoleColor.DarkGray,
            };
            /// <summary>Background color of written lines.</summary>
            public ConsoleColor backgroundColor = ConsoleColor.Black;
            /// <summary>If true, nothing is written when the process has no console window.</summary>
            public bool omitLoggingWithoutConsole = false;
            /// <summary>
            /// If true (default), ERROR and CRITICAL messages are written to the standard error stream, all others to the standard output stream.
            /// If false, all messages are written to the standard output stream (e.g. if a host or pipeline treats any stderr output as failure).
            /// </summary>
            public bool useErrorStream = true;
        }

        /// <summary>
        /// The active configuration. On the first message (and after the configuration object was replaced) it is loaded from storage
        /// and subscribed for changes; afterwards a message only checks a flag for pending storage updates.
        /// </summary>
        public Config config = new Config();

        private Config subscribedConfig;

        /// <inheritdoc/>
        /// <remarks>Messages that are no <see cref="LogMessage"/> are written via <see cref="object.ToString"/> regardless of the configured level.</remarks>
        public void Post<M>(in M message)
        {
            var config = this.config;
            if (config.omitLoggingWithoutConsole && !ConsoleHelper.CheckHasConsole()) return;
            if (message == null) return;            

            // TryUpdateFromStorage costs several times more than the flag check, so it is only called if an update is pending.
            if (subscribedConfig != config)
            {
                config.TryUpdateFromStorage(true);
                subscribedConfig = config;
            }
            else if (config.HasSubscriptionUpdate) config.TryUpdateFromStorage(true);

            if (message is LogMessage logMessage)
            {
                if (logMessage.level <= config.loglevel)
                {
                    string strMsg;
                    using (stringBuilderLock.Lock())
                    {
                        strMsg = logMessage.PrintToStringBuilder(stringBuilder, config.format, config.timeStampFormat).ToString();
                        stringBuilder.Clear();
                    }

                    ConsoleColor? fgColor = null;
                    ConsoleColor? bgColor = config.backgroundColor;
                    if (config.loglevelColors != null && config.loglevelColors.TryGetValue(logMessage.level, out var color)) fgColor = color;

                    if (config.useErrorStream && (logMessage.level == Loglevel.ERROR || logMessage.level == Loglevel.CRITICAL)) ConsoleHelper.WriteLineToError(strMsg, fgColor, bgColor);
                    else ConsoleHelper.WriteLine(strMsg, fgColor, bgColor);
                }
            }
            else
            {
                ConsoleHelper.WriteLine(message.ToString());
            }
        }

        /// <inheritdoc/>
        public void Post<M>(M message)
        {
            Post(in message);
        }



        /// <inheritdoc/>
        public Task PostAsync<M>(M message)
        {
            Post(message);
            return Task.CompletedTask;
        }
    }
}