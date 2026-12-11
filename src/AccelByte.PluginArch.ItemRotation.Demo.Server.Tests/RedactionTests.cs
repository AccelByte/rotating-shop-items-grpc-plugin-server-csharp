// Copyright (c) 2026 AccelByte Inc. All Rights Reserved.
// This is licensed software from AccelByte Inc, for limitations
// and restrictions contact your company contract manager.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Grpc.Core;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

using AccelByte.PluginArch.ItemRotation.Demo.Server.Observability;

namespace AccelByte.PluginArch.ItemRotation.Demo.Server.Tests
{
    /// <summary>
    /// No query value or user:password from a URL leaves the process: not in a span, not in a log
    /// line, not in the error returned to the caller.
    /// </summary>
    public class RedactionTests
    {
        private const string SecretUrl = "https://user:s3cretpass@example.com/cloudsave/v1/records?code=s3cretcode&state=abc#frag";

        private static void AssertNoSecrets(string? text)
        {
            Assert.NotNull(text);
            Assert.DoesNotContain("s3cret", text);
        }

        [Theory]
        [InlineData(SecretUrl, "https://example.com/cloudsave/v1/records?code=REDACTED&state=REDACTED#frag")]
        [InlineData("https://example.com/path", "https://example.com/path")]
        [InlineData("http://127.0.0.1:8080/x?token=t", "http://127.0.0.1:8080/x?token=REDACTED")]
        [InlineData("http://[::1]:8080/x?flag", "http://[::1]:8080/x?flag=REDACTED")]
        [InlineData("http://host:notaport/x?token=t", "REDACTED")]
        public void Url_keeps_the_query_keys_and_drops_values_and_user_info(string raw, string expected)
        {
            Assert.Equal(expected, Redact.Url(raw));
        }

        [Fact]
        public void Text_redacts_every_URL_and_leaves_the_rest_alone()
        {
            var text = $"GET \"{SecretUrl}\" failed; retried (http://a.example/?k=s3cretvalue) after 2s";

            var redacted = Redact.Text(text);

            AssertNoSecrets(redacted);
            Assert.StartsWith("GET \"https://example.com/cloudsave/v1/records?code=REDACTED", redacted);
            Assert.EndsWith("(http://a.example/?k=REDACTED) after 2s", redacted);
            Assert.Equal("record not found", Redact.Text("record not found"));
            Assert.Equal("", Redact.Text(null));
        }

        [Theory]
        [InlineData("request to http://[::1]:8080/x?token=s3cret failed", "request to http://[::1]:8080/x?token=REDACTED failed")]
        [InlineData("POST http://[::1]:4317/x?token=s3cret failed", "POST http://[::1]:4317/x?token=REDACTED failed")]
        [InlineData("GET http://example.com/x?filter[status]=s3cret&b=1 failed", "GET http://example.com/x?filter[status]=REDACTED&b=REDACTED failed")]
        [InlineData("GET http://example.com/x?a[0]=s3cret&a[1]=s3cret2: 500", "GET http://example.com/x?a[0]=REDACTED&a[1]=REDACTED 500")]
        [InlineData("see [http://example.com/x?token=s3cret]", "see [http://example.com/x?token=REDACTED")]
        public void Text_redacts_URLs_with_an_IPv6_host_or_bracketed_query_keys(string raw, string expected)
        {
            var redacted = Redact.Text(raw);

            AssertNoSecrets(redacted);
            Assert.Equal(expected, redacted);
        }

        [Fact]
        public void RecordError_redacts_URLs_in_the_span_exception_event()
        {
            using var spans = new SpanCollector();

            using (Obs.StartSpan("Test.RecordError"))
            {
                Obs.RecordError(new ListLogger<RedactionTests>(), new HttpRequestException($"request to {SecretUrl} failed"), "call failed");
            }

            var exceptionEvent = Assert.Single(Assert.Single(spans.Stopped).Events);
            Assert.Equal("exception", exceptionEvent.Name);
            var tags = exceptionEvent.Tags.ToDictionary(t => t.Key, t => t.Value?.ToString());
            Assert.Equal("System.Net.Http.HttpRequestException", tags["exception.type"]);
            AssertNoSecrets(tags["exception.message"]);
            AssertNoSecrets(tags["exception.stacktrace"]);
            Assert.Contains("code=REDACTED", tags["exception.message"]);
        }

        [Fact]
        public void The_log_line_error_field_is_redacted()
        {
            var line = ExtendJsonConsoleFormatter.Format(
                LogLevel.Error, "app", "call failed", new HttpRequestException($"request to {SecretUrl} failed"), null, null);

            AssertNoSecrets(line);
            Assert.Contains("code=REDACTED", JsonDocument.Parse(line).RootElement.GetProperty("error").GetString());
        }

        [Fact]
        public void The_text_log_line_error_is_redacted()
        {
            var line = ExtendTextConsoleFormatter.Format(
                LogLevel.Error, "app", "call failed", Thrown(new HttpRequestException($"request to {SecretUrl} failed")), null, null);

            AssertNoSecrets(line);
            Assert.Contains("call failed", line);
            Assert.Contains("code=REDACTED", line);
            Assert.Contains("error.type=HttpRequestException", line);
            Assert.DoesNotContain(Environment.NewLine, line);
        }

        [Fact]
        public void LOG_FORMAT_text_writes_no_secret_or_stack_trace()
        {
            // The real pipeline, as Program.cs builds it, so a provider that writes the raw
            // exception (the built-in simple console appends Exception.ToString()) fails here.
            var console = new StringWriter();
            var original = Console.Out;
            Console.SetOut(console);
            try
            {
                using (var services = new ServiceCollection()
                    .AddLogging(builder => builder.AddExtendLogging("text", "info"))
                    .BuildServiceProvider())
                {
                    var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("app");
                    Obs.RecordError(logger, Thrown(new HttpRequestException($"request to {SecretUrl} failed")), "call failed",
                        (Telemetry.AgsUserId, "u-1"));
                }
                // Disposing the provider flushes the console logger's queue.
            }
            finally
            {
                Console.SetOut(original);
            }

            var output = console.ToString();
            AssertNoSecrets(output);
            Assert.Contains("call failed", output);
            Assert.Contains("code=REDACTED", output);
            Assert.Contains($"{Telemetry.AgsUserId}=u-1", output);
            Assert.DoesNotContain(nameof(Thrown), output);
        }

        /// <summary>The exception as thrown, so it carries a stack trace.</summary>
        private static Exception Thrown(Exception exception)
        {
            try
            {
                throw exception;
            }
            catch (Exception caught)
            {
                return caught;
            }
        }

        [Fact]
        public async Task An_unhandled_exception_is_rethrown_so_its_detail_never_reaches_the_caller()
        {
            var interceptor = new ExceptionHandlingInterceptor(new ListLogger<ExceptionHandlingInterceptor>());

            // The original exception is rethrown, and gRPC answers it with the generic
            // "Exception was thrown by handler." (detailed errors are off), so the URL stays in-process.
            await Assert.ThrowsAsync<HttpRequestException>(() => interceptor.UnaryServerHandler<string, string>(
                "request", null!, (_, _) => throw new HttpRequestException($"request to {SecretUrl} failed")));
        }

        private sealed class EndedSpans : BaseProcessor<Activity>
        {
            public List<Activity> Ended { get; } = new();

            public override void OnEnd(Activity data) => Ended.Add(data);
        }

        /// <summary>
        /// The HttpClient instrumentation redacts url.full itself; this guards against a package
        /// upgrade or setting that turns that off. Nothing listens on port 9, so the call fails
        /// fast without leaving the machine.
        /// </summary>
        [Fact]
        public async Task Outbound_HTTP_spans_do_not_record_query_values_or_user_info()
        {
            var ended = new EndedSpans();
            using (OpenTelemetry.Sdk.CreateTracerProviderBuilder()
                .AddHttpClientInstrumentation()
                .AddProcessor(ended)
                .Build())
            {
                using var client = new HttpClient();
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    client.GetAsync("http://user:s3cretpass@127.0.0.1:9/cloudsave/x?code=s3cretcode&state=abc"));
            }

            var urlFull = Assert.Single(ended.Ended).GetTagItem("url.full")?.ToString();
            AssertNoSecrets(urlFull);
            Assert.Equal("http://127.0.0.1:9/cloudsave/x?code=Redacted&state=Redacted", urlFull);
        }
    }
}
