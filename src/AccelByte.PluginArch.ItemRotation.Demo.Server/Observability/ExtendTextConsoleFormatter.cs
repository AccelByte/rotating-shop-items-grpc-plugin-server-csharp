// Copyright (c) 2026 AccelByte Inc. All Rights Reserved.
// This is licensed software from AccelByte Inc, for limitations
// and restrictions contact your company contract manager.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace AccelByte.PluginArch.ItemRotation.Demo.Server.Observability
{
    /// <summary>
    /// The <c>LOG_FORMAT=text</c> formatter: one readable line per record, with the same fields
    /// as <see cref="ExtendJsonConsoleFormatter"/>, scope fields included as <c>key=value</c>.
    ///
    /// <para>Like the JSON formatter it writes an exception only as <c>error</c>, the redacted
    /// <see cref="Obs.ErrorText"/>, and <c>error.type</c>. It never writes
    /// <c>Exception.ToString()</c>, which is what the built-in simple console formatter appends:
    /// the raw message, with any URL query values or user:password it quotes, and the stack
    /// trace.</para>
    /// </summary>
    public sealed class ExtendTextConsoleFormatter : ConsoleFormatter
    {
        public const string FormatterName = "extend-text";

        public ExtendTextConsoleFormatter()
            : base(FormatterName)
        {
        }

        public override void Write<TState>(
            in LogEntry<TState> logEntry,
            IExternalScopeProvider? scopeProvider,
            TextWriter textWriter)
        {
            var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
            if (message is null && logEntry.Exception is null)
            {
                return;
            }

            textWriter.WriteLine(Format(
                logEntry.LogLevel, logEntry.Category, message, logEntry.Exception, scopeProvider, Activity.Current));
        }

        /// <summary>Builds one text log line. Separate from <see cref="Write"/> so tests can call it.</summary>
        public static string Format(
            LogLevel level,
            string category,
            string? message,
            Exception? exception,
            IExternalScopeProvider? scopeProvider,
            Activity? activity)
        {
            // As in the JSON line, a key the formatter writes is not written again by a scope.
            var written = new HashSet<string>(StringComparer.Ordinal);

            var line = new StringBuilder()
                .Append(DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))
                .Append(' ')
                .Append(ExtendJsonConsoleFormatter.LevelName(level).PadRight(5))
                .Append(' ')
                .Append(category)
                .Append(": ")
                .Append(OneLine(message));

            if (activity is not null)
            {
                line.Append(" trace_id=").Append(activity.TraceId.ToHexString())
                    .Append(" span_id=").Append(activity.SpanId.ToHexString());
                written.Add("trace_id");
                written.Add("span_id");
            }

            if (exception is not null)
            {
                // Redacted: the message can quote the URL of a failed HTTP call.
                line.Append(" error=\"").Append(OneLine(Obs.ErrorText(exception))).Append('"')
                    .Append(' ').Append(Telemetry.ErrorType).Append('=').Append(Obs.ErrorType(exception));
                written.Add("error");
                written.Add(Telemetry.ErrorType);
            }

            foreach (var (key, value) in ExtendJsonConsoleFormatter.ScopeFields(scopeProvider))
            {
                if (written.Add(key))
                {
                    line.Append(' ').Append(key).Append('=').Append(Value(value));
                }
            }

            return line.ToString();
        }

        private static string OneLine(string? text) =>
            (text ?? string.Empty).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');

        // Quoted when empty or holding a space, quote or '=', so the line still splits into key=value pairs.
        private static string Value(string value)
        {
            value = OneLine(value);
            return value.Length == 0 || value.IndexOfAny(new[] { ' ', '"', '=' }) >= 0
                ? "\"" + value.Replace("\"", "\\\"") + "\""
                : value;
        }
    }
}
