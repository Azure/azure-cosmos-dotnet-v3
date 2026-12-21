//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if NET8_0_OR_GREATER
namespace Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests
{
    using System;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;

    internal static class CompatibilityMatrixEndpoint
    {
        internal static Uri Validate(string endpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                uri.AbsolutePath != "/" ||
                uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 ||
                uri.Fragment.Length != 0)
            {
                throw new ArgumentException("The compatibility matrix requires a loopback HTTPS emulator origin.", nameof(endpoint));
            }

            if (string.Equals(uri.IdnHost, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                // Use a literal address so even a changed hosts file cannot send the emulator key elsewhere.
                return new UriBuilder(uri) { Host = IPAddress.Loopback.ToString() }.Uri;
            }

            if (!IPAddress.TryParse(uri.IdnHost, out IPAddress address) || !IPAddress.IsLoopback(address))
            {
                throw new ArgumentException("The compatibility matrix requires a loopback HTTPS emulator origin.", nameof(endpoint));
            }

            return uri;
        }

        internal static HttpClient CreateClient(Uri endpoint) => new(CreateHandler(endpoint));

        internal static LoopbackHandler CreateHandler(Uri endpoint)
        {
            Uri origin = Validate(endpoint?.AbsoluteUri);
            return new LoopbackHandler(
                origin,
                new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = false,
                    ServerCertificateCustomValidationCallback = (request, _, _, _) => MatchesOrigin(origin, request.RequestUri),
                });
        }

        private static bool MatchesOrigin(Uri origin, Uri destination)
        {
            return destination != null &&
                destination.IsAbsoluteUri &&
                destination.Scheme == origin.Scheme &&
                destination.IdnHost == origin.IdnHost &&
                destination.Port == origin.Port &&
                destination.UserInfo.Length == 0;
        }

        internal sealed class LoopbackHandler : DelegatingHandler
        {
            private readonly Uri origin;

            public LoopbackHandler(Uri origin, HttpMessageHandler innerHandler)
                : base(innerHandler)
            {
                this.origin = origin;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                this.ValidateRequest(request);
                return base.SendAsync(request, cancellationToken);
            }

            protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                this.ValidateRequest(request);
                return base.Send(request, cancellationToken);
            }

            private void ValidateRequest(HttpRequestMessage request)
            {
                if (!MatchesOrigin(this.origin, request.RequestUri) || request.Headers.Host != null)
                {
                    throw new InvalidOperationException("The compatibility matrix may only send requests to the configured loopback origin.");
                }
            }
        }
    }
}
#endif
