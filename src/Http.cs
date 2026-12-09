using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace UsageWidget
{
    /// <summary>A failure worth showing to the user, optionally with a server-requested retry delay.</summary>
    sealed class SourceException : Exception
    {
        public TimeSpan? RetryAfter { get; }
        public bool AuthProblem { get; }

        public SourceException(string message, TimeSpan? retryAfter = null, bool authProblem = false) : base(message)
        {
            RetryAfter = retryAfter;
            AuthProblem = authProblem;
        }
    }

    sealed class HttpResult
    {
        public int Status;
        public string Body;
        public TimeSpan? RetryAfter;
        public bool Ok => Status >= 200 && Status < 300;

        /// <summary>Throws a readable SourceException for non-2xx responses.</summary>
        public HttpResult Ensure(string service)
        {
            if (Ok) return this;
            switch (Status)
            {
                case 401:
                case 403:
                    throw new SourceException($"{service} rejected the sign-in (HTTP {Status}). Sign in again.", authProblem: true);
                case 429:
                    throw new SourceException($"{service} is rate limiting usage checks. Backing off.", RetryAfter ?? TimeSpan.FromMinutes(5));
                default:
                    throw new SourceException($"{service} returned HTTP {Status}.");
            }
        }
    }

    /// <summary>
    /// Thin HttpWebRequest wrapper (System.dll is already loaded, System.Net.Http is not), with a real
    /// timeout for async calls. Keep-alive connections are reused between polls.
    /// </summary>
    static class Http
    {
        public static async Task<HttpResult> SendAsync(
            string method,
            string url,
            IDictionary<string, string> headers = null,
            string body = null,
            string contentType = null,
            string userAgent = null,
            int timeoutMs = 15000)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = method;
            request.Accept = "application/json";
            request.UserAgent = userAgent;
            request.AllowAutoRedirect = false;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            if (headers != null)
                foreach (var header in headers) request.Headers[header.Key] = header.Value;

            Task<HttpResult> work = ExecuteAsync(request, body, contentType);
            Task finished = await Task.WhenAny(work, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (finished != work)
            {
                request.Abort();
                _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new SourceException("The request timed out.");
            }
            return await work.ConfigureAwait(false);
        }

        static async Task<HttpResult> ExecuteAsync(HttpWebRequest request, string body, string contentType)
        {
            if (body != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                request.ContentType = contentType ?? "application/json";
                request.ContentLength = bytes.Length;
                try
                {
                    using (Stream stream = await request.GetRequestStreamAsync().ConfigureAwait(false))
                        await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                }
                catch (WebException ex) { throw new SourceException(Describe(ex)); }
            }

            HttpWebResponse response;
            try
            {
                response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false);
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse errorResponse)
            {
                response = errorResponse;
            }
            catch (WebException ex)
            {
                throw new SourceException(Describe(ex));
            }

            using (response)
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                string text = await reader.ReadToEndAsync().ConfigureAwait(false);
                TimeSpan? retryAfter = int.TryParse(response.Headers["Retry-After"], out int seconds) && seconds > 0
                    ? TimeSpan.FromSeconds(Math.Min(seconds, 3600))
                    : (TimeSpan?)null;
                return new HttpResult { Status = (int)response.StatusCode, Body = text, RetryAfter = retryAfter };
            }
        }

        static string Describe(WebException ex)
        {
            switch (ex.Status)
            {
                case WebExceptionStatus.NameResolutionFailure:
                case WebExceptionStatus.ConnectFailure:
                    return "Offline or the service is unreachable.";
                case WebExceptionStatus.RequestCanceled:
                case WebExceptionStatus.Timeout:
                    return "The request timed out.";
                case WebExceptionStatus.TrustFailure:
                case WebExceptionStatus.SecureChannelFailure:
                    return "Secure connection failed (TLS).";
                default:
                    return "Network error: " + ex.Status;
            }
        }
    }
}
