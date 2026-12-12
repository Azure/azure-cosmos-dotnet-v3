//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Net.Security;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Diagnostics;
    using Microsoft.Azure.Cosmos.Telemetry;
    using Microsoft.Azure.Cosmos.Telemetry.Models;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Cosmos.Tracing.TraceData;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class CosmosHttpClientCoreTests
    {
        [TestMethod]
        [Owner("aavasthy")]
        public async Task ClientIdHeaderIsSentOnGetDatabaseAccountCallAsync()
        {
            string clientId = Guid.NewGuid().ToString();
            string observedClientId = null;

            Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                observedClientId = request.Headers.TryGetValues(CosmosHttpClientCore.ClientIdHeaderName, out IEnumerable<string> values)
                    ? values.Single()
                    : null;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
            }

            ConnectionPolicy connectionPolicy = new ConnectionPolicy
            {
                HttpClientFactory = () => new HttpClient(new MockMessageHandler(sendFunc)),
            };

            using CosmosHttpClient cosmosHttpClient = CosmosHttpClientCore.CreateWithConnectionPolicy(
                apiType: default,
                eventSource: DocumentClientEventSource.Instance,
                connectionPolicy: connectionPolicy,
                httpMessageHandler: null,
                sendingRequestEventArgs: null,
                receivedResponseEventArgs: null,
                clientId: clientId);

            using ITrace trace = Trace.GetRootTrace(nameof(ClientIdHeaderIsSentOnGetDatabaseAccountCallAsync));

            // Exercises the exact code path used by GatewayAccountReader for a
            // GetDatabaseAccount call (GetAsync with ResourceType.DatabaseAccount).
            await cosmosHttpClient.GetAsync(
                uri: new Uri("http://localhost"),
                additionalHeaders: new RequestNameValueCollection(),
                resourceType: ResourceType.DatabaseAccount,
                timeoutPolicy: HttpTimeoutPolicyControlPlaneRead.Instance,
                clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                cancellationToken: default,
                documentServiceRequest: CreateDocumentServiceRequestByOperation(ResourceType.DatabaseAccount, OperationType.Read));

            Assert.AreEqual(clientId, observedClientId, "GetDatabaseAccount calls must carry the client id header.");
        }

        [TestMethod]
        [Owner("aavasthy")]
        public async Task ClientIdHeaderIsSentOnEveryRequestIncludingRetriesAsync()
        {
            string clientId = Guid.NewGuid().ToString();
            List<string> observedClientIds = new List<string>();

            Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                observedClientIds.Add(
                    request.Headers.TryGetValues(CosmosHttpClientCore.ClientIdHeaderName, out IEnumerable<string> values)
                        ? values.Single()
                        : null);

                // Force the default HttpTimeoutPolicy to retry so we can assert the header
                // is present on retried requests as well.
                throw new OperationCanceledException("Injected failure to trigger a retry.");
            }

            ConnectionPolicy connectionPolicy = new ConnectionPolicy
            {
                HttpClientFactory = () => new HttpClient(new MockMessageHandler(sendFunc)),
            };

            using CosmosHttpClient cosmosHttpClient = CosmosHttpClientCore.CreateWithConnectionPolicy(
                apiType: default,
                eventSource: DocumentClientEventSource.Instance,
                connectionPolicy: connectionPolicy,
                httpMessageHandler: null,
                sendingRequestEventArgs: null,
                receivedResponseEventArgs: null,
                clientId: clientId);

            try
            {
                using ITrace trace = Trace.GetRootTrace(nameof(ClientIdHeaderIsSentOnEveryRequestIncludingRetriesAsync));
                await cosmosHttpClient.SendHttpAsync(
                    () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost"))),
                    resourceType: ResourceType.Collection,
                    timeoutPolicy: HttpTimeoutPolicyDefault.Instance,
                    clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                    cancellationToken: default,
                    documentServiceRequest: CreateDocumentServiceRequestByOperation(ResourceType.Collection, OperationType.Read));
            }
            catch (Exception)
            {
                // Ignore: the injected failure surfaces after retries are exhausted.
            }

            Assert.IsTrue(observedClientIds.Count > 1, "The default HttpTimeoutPolicy should have retried the request.");
            Assert.IsTrue(
                observedClientIds.All(id => id == clientId),
                $"Every request (including retries) must carry the same '{CosmosHttpClientCore.ClientIdHeaderName}' header. Observed: [{string.Join(", ", observedClientIds)}]");
        }

        [TestMethod]
        [Owner("aavasthy")]
        public async Task ClientIdHeaderIsNotAddedWhenClientIdIsNullAsync()
        {
            bool headerPresent = true;

            Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                headerPresent = request.Headers.Contains(CosmosHttpClientCore.ClientIdHeaderName);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            ConnectionPolicy connectionPolicy = new ConnectionPolicy
            {
                HttpClientFactory = () => new HttpClient(new MockMessageHandler(sendFunc)),
            };

            using CosmosHttpClient cosmosHttpClient = CosmosHttpClientCore.CreateWithConnectionPolicy(
                apiType: default,
                eventSource: DocumentClientEventSource.Instance,
                connectionPolicy: connectionPolicy,
                httpMessageHandler: null,
                sendingRequestEventArgs: null,
                receivedResponseEventArgs: null,
                clientId: null);

            using ITrace trace = Trace.GetRootTrace(nameof(ClientIdHeaderIsNotAddedWhenClientIdIsNullAsync));
            await cosmosHttpClient.SendHttpAsync(
                () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost"))),
                resourceType: ResourceType.Collection,
                timeoutPolicy: HttpTimeoutPolicyDefault.Instance,
                clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                cancellationToken: default,
                documentServiceRequest: CreateDocumentServiceRequestByOperation(ResourceType.Collection, OperationType.Read));

            Assert.IsFalse(headerPresent, "No client id header should be sent when the client id is null.");
        }

        [TestMethod]
        public async Task ResponseMessageHasRequestMessageAsync()
        {
            // We don't set the RequestMessage property on purpose on the Failed response
            // This will make it go through GatewayStoreClient.CreateDocumentClientExceptionAsync
            static Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("test")
                };
                return Task.FromResult(response);
            }

            DocumentClientEventSource eventSource = DocumentClientEventSource.Instance;
            HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
            CosmosHttpClient cosmoshttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

            HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, new Uri("http://localhost"));

            using (ITrace trace = Trace.GetRootTrace(nameof(ResponseMessageHasRequestMessageAsync)))
            {
                HttpResponseMessage responseMessage = await cosmoshttpClient.SendHttpAsync(() =>
                    new ValueTask<HttpRequestMessage>(httpRequestMessage),
                    ResourceType.Collection,
                    timeoutPolicy: HttpTimeoutPolicyDefault.Instance,
                    new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                    default);

                Assert.AreEqual(httpRequestMessage, responseMessage.RequestMessage);
            }
        }

        [TestMethod]
        [TestCategory("Flaky")]
        [Timeout(120000)]
        public async Task RetryTransientIssuesTestAsync()
        {
            using CancellationTokenSource cancellationTokenSource1 = new CancellationTokenSource();
            using CancellationTokenSource cancellationTokenSource2 = CancellationTokenSource.CreateLinkedTokenSource(cancellationTokenSource1.Token);
            cancellationTokenSource2.Cancel();
            Assert.IsFalse(cancellationTokenSource1.IsCancellationRequested);

            IReadOnlyDictionary<HttpTimeoutPolicy, IReadOnlyList<TimeSpan>> timeoutMap = new Dictionary<HttpTimeoutPolicy, IReadOnlyList<TimeSpan>>()
            {
                {HttpTimeoutPolicyControlPlaneRead.Instance,  new List<TimeSpan>()
                {
                    TimeSpan.FromSeconds(6),
                    TimeSpan.FromSeconds(11),
                    TimeSpan.FromSeconds(21)
                }},
                {HttpTimeoutPolicyControlPlaneRetriableHotPath.Instance,  new List<TimeSpan>()
                {
                    TimeSpan.FromSeconds(2),
                    TimeSpan.FromSeconds(6),
                    TimeSpan.FromSeconds(66)
                }},
            };

            foreach (KeyValuePair<HttpTimeoutPolicy, IReadOnlyList<TimeSpan>> currentTimeoutPolicy in timeoutMap)
            {
                int count = 0;
                async Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    count++;

                    if (count == 1)
                    {
                        Assert.IsFalse(cancellationToken.IsCancellationRequested);
                        await Task.Delay(currentTimeoutPolicy.Value[0]);
                        cancellationToken.ThrowIfCancellationRequested();
                        Assert.Fail("Cancellation token should be canceled");
                    }

                    if (count == 2)
                    {
                        Assert.IsFalse(cancellationToken.IsCancellationRequested);
                        await Task.Delay(currentTimeoutPolicy.Value[1]);
                        cancellationToken.ThrowIfCancellationRequested();
                        Assert.Fail("Cancellation token should be canceled");
                    }

                    if (count == 3)
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }

                    throw new Exception("Should not return after the success");
                }

                DocumentClientEventSource eventSource = DocumentClientEventSource.Instance;
                HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
                using CosmosHttpClient cosmoshttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

                using (ITrace trace = Trace.GetRootTrace(nameof(RetryTransientIssuesTestAsync)))
                {
                    HttpResponseMessage responseMessage = await cosmoshttpClient.SendHttpAsync(() =>
                    new ValueTask<HttpRequestMessage>(
                        result: new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost"))),
                        resourceType: ResourceType.Collection,
                        timeoutPolicy: currentTimeoutPolicy.Key,
                        clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                        cancellationToken: default,
                        documentServiceRequest: CreateDocumentServiceRequestByOperation(ResourceType.Collection, OperationType.Read));

                    Assert.AreEqual(HttpStatusCode.OK, responseMessage.StatusCode);
                }
            }
        }

        [TestMethod]
        public void VerifyShouldRetryOnResponseTest()
        {
            foreach (HttpStatusCode statusCode in Enum.GetValues(typeof(HttpStatusCode)))
            {
                HttpResponseMessage responseMessage = new HttpResponseMessage(statusCode);
                Assert.IsFalse(HttpTimeoutPolicyDefault.Instance.ShouldRetryBasedOnResponse(HttpMethod.Get, responseMessage));
                Assert.IsFalse(HttpTimeoutPolicyControlPlaneRead.Instance.ShouldRetryBasedOnResponse(HttpMethod.Get, responseMessage));

                Assert.IsFalse(HttpTimeoutPolicyDefault.Instance.ShouldRetryBasedOnResponse(HttpMethod.Put, responseMessage));
                Assert.IsFalse(HttpTimeoutPolicyControlPlaneRead.Instance.ShouldRetryBasedOnResponse(HttpMethod.Put, responseMessage));

                Assert.IsFalse(HttpTimeoutPolicyNoRetry.Instance.ShouldRetryBasedOnResponse(HttpMethod.Put, responseMessage));
                Assert.IsFalse(HttpTimeoutPolicyNoRetry.Instance.ShouldRetryBasedOnResponse(HttpMethod.Get, responseMessage));

                if (statusCode == HttpStatusCode.RequestTimeout)
                {
                    Assert.IsTrue(HttpTimeoutPolicyControlPlaneRetriableHotPath.Instance.ShouldRetryBasedOnResponse(HttpMethod.Get, responseMessage));
                    Assert.IsTrue(HttpTimeoutPolicyControlPlaneRetriableHotPath.Instance.ShouldRetryBasedOnResponse(HttpMethod.Put, responseMessage));
                }
                else
                {
                    Assert.IsFalse(HttpTimeoutPolicyControlPlaneRetriableHotPath.Instance.ShouldRetryBasedOnResponse(HttpMethod.Get, responseMessage));
                    Assert.IsFalse(HttpTimeoutPolicyControlPlaneRetriableHotPath.Instance.ShouldRetryBasedOnResponse(HttpMethod.Put, responseMessage));
                }
            }
        }

        [TestMethod]
        public async Task RetryTransient408sTestAsync()
        {
            int count = 0;
            async Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                count++;

                if (count <= 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10));
                    return new HttpResponseMessage(HttpStatusCode.RequestTimeout);
                }

                if (count == 3)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10));
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                throw new Exception("Should not return after the success");
            }

            DocumentClientEventSource eventSource = DocumentClientEventSource.Instance;
            HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
            using CosmosHttpClient cosmoshttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

            using (ITrace trace = Trace.GetRootTrace(nameof(RetryTransient408sTestAsync)))
            {
                HttpResponseMessage responseMessage = await cosmoshttpClient.SendHttpAsync(() =>
                new ValueTask<HttpRequestMessage>(
                    result: new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost"))),
                    resourceType: ResourceType.Collection,
                    timeoutPolicy: HttpTimeoutPolicyControlPlaneRetriableHotPath.Instance,
                    clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                    cancellationToken: default);

                Assert.AreEqual(HttpStatusCode.OK, responseMessage.StatusCode);
            }
        }

        [TestMethod]
        public async Task DoesNotRetryTransient408sOnDefaultPolicyTestAsync()
        {
            int count = 0;
            async Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                count++;

                if (count <= 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10));
                    return new HttpResponseMessage(HttpStatusCode.RequestTimeout);
                }

                if (count == 3)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10));
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                throw new Exception("Should not return after the success");
            }

            DocumentClientEventSource eventSource = DocumentClientEventSource.Instance;
            HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
            using CosmosHttpClient cosmoshttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

            using (ITrace trace = Trace.GetRootTrace(nameof(DoesNotRetryTransient408sOnDefaultPolicyTestAsync)))
            {
                HttpResponseMessage responseMessage = await cosmoshttpClient.SendHttpAsync(() =>
                new ValueTask<HttpRequestMessage>(
                    result: new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost"))),
                    resourceType: ResourceType.Collection,
                    timeoutPolicy: HttpTimeoutPolicyControlPlaneRead.Instance,
                    clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                    cancellationToken: default);

                Assert.AreEqual(HttpStatusCode.RequestTimeout, responseMessage.StatusCode, "Should be a request timeout");
            }
        }

        [TestMethod]
        public async Task Retry3TimesOnDefaultPolicyTestAsync()
        {
            int count = 0;
            Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                count++;

                throw new OperationCanceledException("API with exception");

            }

            DocumentClientEventSource eventSource = DocumentClientEventSource.Instance;
            HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
            using CosmosHttpClient cosmoshttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

            try
            {
                using (ITrace trace = Trace.GetRootTrace(nameof(Retry3TimesOnDefaultPolicyTestAsync)))
                {
                    HttpResponseMessage responseMessage = await cosmoshttpClient.SendHttpAsync(() =>
                    new ValueTask<HttpRequestMessage>(
                        result: new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost"))),
                        resourceType: ResourceType.Collection,
                        timeoutPolicy: HttpTimeoutPolicyDefault.Instance,
                        clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                        cancellationToken: default,
                        documentServiceRequest: CreateDocumentServiceRequestByOperation(ResourceType.Collection, OperationType.Read));
                }
            }
            catch (Exception)
            {
                //Ignore the exception
            }

            Assert.AreEqual(3, count, "Should retry 3 times");
        }

        [TestMethod]
        public async Task HttpTimeoutThrow503TestAsync()
        {

            async Task TestScenarioAsync(HttpMethod method, ResourceType resourceType, OperationType operationType, HttpTimeoutPolicy timeoutPolicy, Type expectedException, int expectedNumberOfRetrys)
            {
                int count = 0;
                Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    count++;

                    throw new OperationCanceledException("API with exception");

                }

                DocumentClientEventSource eventSource = DocumentClientEventSource.Instance;
                HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
                using CosmosHttpClient cosmoshttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

                try
                {
                    using (ITrace trace = Trace.GetRootTrace(nameof(NoRetryOnNoRetryPolicyTestAsync)))
                    {
                        HttpResponseMessage responseMessage1 = await cosmoshttpClient.SendHttpAsync(() =>
                        new ValueTask<HttpRequestMessage>(
                            result: new HttpRequestMessage(method, new Uri("http://localhost"))),
                            resourceType: resourceType,
                            timeoutPolicy: timeoutPolicy,
                            clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                            cancellationToken: default,
                            documentServiceRequest: CreateDocumentServiceRequestByOperation(resourceType, operationType));
                    }
                }
                catch (Exception e)
                {
                    Assert.AreEqual(expectedNumberOfRetrys, count, "Should retry 3 times for read methods, for writes should only be tried once");
                    Assert.AreEqual(e.GetType(), expectedException);

                    if (e.GetType() == typeof(CosmosException))
                    {
                        CosmosException cosmosException = (CosmosException)e;
                        Assert.AreEqual(cosmosException.StatusCode, System.Net.HttpStatusCode.ServiceUnavailable);
                        Assert.AreEqual((int)cosmosException.SubStatusCode, (int)SubStatusCodes.TransportGenerated503);

                        Assert.IsNotNull(cosmosException.Trace);
                        Assert.AreNotEqual(cosmosException.Trace, NoOpTrace.Singleton);
                    }
                }

            }

            //Data plane read
            await TestScenarioAsync(HttpMethod.Get, ResourceType.Document, OperationType.Read, HttpTimeoutPolicyDefault.InstanceShouldThrow503OnTimeout, typeof(CosmosException), 3);

            //Data plane write (Should throw a 408 OperationCanceledException rather than a 503)
            await TestScenarioAsync(HttpMethod.Post, ResourceType.Document, OperationType.Upsert, HttpTimeoutPolicyDefault.Instance, typeof(TaskCanceledException), 1);

            //Meta data read
            await TestScenarioAsync(HttpMethod.Get, ResourceType.Database, OperationType.Read, HttpTimeoutPolicyDefault.InstanceShouldThrow503OnTimeout, typeof(CosmosException), 3);

            //Query plan read (note all query plan operations are reads).
            await TestScenarioAsync(HttpMethod.Get, ResourceType.Document, OperationType.Read, HttpTimeoutPolicyDefault.InstanceShouldThrow503OnTimeout, typeof(CosmosException), 3);

            //Metadata Write (Should throw a 408 OperationCanceledException rather than a 503)
            await TestScenarioAsync(HttpMethod.Post, ResourceType.Document, OperationType.Upsert, HttpTimeoutPolicyDefault.Instance, typeof(TaskCanceledException), 1);
        }

        [TestMethod]
        public async Task NoRetryOnNoRetryPolicyTestAsync()
        {
            int count = 0;
            Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (count == 0)
                {
                    Assert.IsFalse(cancellationToken.IsCancellationRequested);
                }
                count++;

                throw new OperationCanceledException("API with exception");
            }

            DocumentClientEventSource eventSource = DocumentClientEventSource.Instance;
            HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
            using CosmosHttpClient cosmoshttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

            try
            {
                using (ITrace trace = Trace.GetRootTrace(nameof(NoRetryOnNoRetryPolicyTestAsync)))
                {
                    HttpResponseMessage responseMessage = await cosmoshttpClient.SendHttpAsync(() =>
                    new ValueTask<HttpRequestMessage>(
                        result: new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost"))),
                        resourceType: ResourceType.Collection,
                        timeoutPolicy: HttpTimeoutPolicyNoRetry.Instance,
                        clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                        cancellationToken: default);
                }
            }
            catch (Exception)
            {
                //Ignore the exception
            }

            Assert.AreEqual(1, count, "Should not retry at all");
        }

        [TestMethod]
        [TestCategory("Flaky")]
        [Timeout(120000)]
        public async Task RetryTransientIssuesForQueryPlanTestAsync()
        {
            DocumentServiceRequest documentServiceRequest = DocumentServiceRequest.Create(
                OperationType.QueryPlan,
                ResourceType.Document,
                @"dbs/1889fcb0-7d02-41a4-94c9-189f6aa1b444/colls/c264ae0f-7708-46fb-a015-29a40ea3c18b",
                new MemoryStream(),
                AuthorizationTokenType.PrimaryMasterKey,
                new Documents.Collections.RequestNameValueCollection());

            HttpTimeoutPolicy retryPolicy = HttpTimeoutPolicy.GetTimeoutPolicy(documentServiceRequest);
            Assert.AreEqual(HttpTimeoutPolicyControlPlaneRetriableHotPath.InstanceShouldThrow503OnTimeout, retryPolicy);

            int count = 0;
            IEnumerator<(TimeSpan requestTimeout, TimeSpan delayForNextRequest)> retry = retryPolicy.GetTimeoutEnumerator();
            async Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                count++;
                retry.MoveNext();

                if (count <= 2)
                {
                    Assert.IsFalse(cancellationToken.IsCancellationRequested);
                    await Task.Delay(retry.Current.requestTimeout + TimeSpan.FromSeconds(1));
                    cancellationToken.ThrowIfCancellationRequested();
                    Assert.Fail("Cancellation token should be canceled");
                }

                if (count == 3)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                throw new Exception("Should not return after the success");
            }

            DocumentClientEventSource eventSource = DocumentClientEventSource.Instance;
            HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
            using CosmosHttpClient cosmoshttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

            using (ITrace trace = Trace.GetRootTrace(nameof(RetryTransientIssuesForQueryPlanTestAsync)))
            {
                HttpResponseMessage responseMessage = await cosmoshttpClient.SendHttpAsync(() =>
                    new ValueTask<HttpRequestMessage>(
                        result: new HttpRequestMessage(HttpMethod.Post, new Uri("http://localhost"))),
                        resourceType: ResourceType.Document,
                        timeoutPolicy: HttpTimeoutPolicyControlPlaneRetriableHotPath.Instance,
                        clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                        cancellationToken: default,
                        documentServiceRequest: documentServiceRequest);

                Assert.AreEqual(HttpStatusCode.OK, responseMessage.StatusCode);
            }
        }

        [TestMethod]
        public void CreateSocketsHttpHandlerCreatesCorrectValueType()
        {
            int gatewayLimit = 10;
            IWebProxy webProxy = null;
            Func<X509Certificate2, X509Chain, SslPolicyErrors, bool> serverCertificateCustomValidationCallback = (certificate2, x509Chain, sslPolicyErrors) => false;

            HttpMessageHandler handler = CosmosHttpClientCore.CreateSocketsHttpHandlerHelper(
                gatewayLimit,
                webProxy,
                serverCertificateCustomValidationCallback);

            Assert.AreEqual(Type.GetType("System.Net.Http.SocketsHttpHandler, System.Net.Http"), handler.GetType());
            SocketsHttpHandler socketsHandler = (SocketsHttpHandler)handler;

            Assert.IsTrue(TimeSpan.FromMinutes(5.5) >= socketsHandler.PooledConnectionLifetime);
            Assert.IsTrue(TimeSpan.FromMinutes(5) <= socketsHandler.PooledConnectionLifetime);
            Assert.AreEqual(webProxy, socketsHandler.Proxy);
            Assert.AreEqual(gatewayLimit, socketsHandler.MaxConnectionsPerServer);
            Assert.IsTrue(socketsHandler.EnableMultipleHttp2Connections, "EnableMultipleHttp2Connections should be true for HTTP/2 thin client support");

            // HTTP/2 PING keep-alive: detects broken connections lingering in the pool
            Assert.AreEqual(TimeSpan.FromSeconds(1), socketsHandler.KeepAlivePingDelay, "KeepAlivePingDelay should be 1 second for HTTP/2 connection health monitoring");
            Assert.AreEqual(TimeSpan.FromSeconds(2), socketsHandler.KeepAlivePingTimeout, "KeepAlivePingTimeout should be 2 seconds");
            Assert.AreEqual(HttpKeepAlivePingPolicy.Always, socketsHandler.KeepAlivePingPolicy, "KeepAlivePingPolicy should be Always to detect broken idle connections");

            //Create cert for test
            X509Certificate2 x509Certificate2 = new CertificateRequest("cn=www.test", ECDsa.Create(), HashAlgorithmName.SHA256).CreateSelfSigned(DateTime.Now, DateTime.Now.AddYears(1));
            X509Chain x509Chain = new X509Chain();
            SslPolicyErrors sslPolicyErrors = new SslPolicyErrors();
            Assert.IsFalse(socketsHandler.SslOptions.RemoteCertificateValidationCallback.Invoke(new object(), x509Certificate2, x509Chain, sslPolicyErrors));
        }

        [TestMethod]
        public void CreateHttpClientHandlerCreatesCorrectValueType()
        {
            int gatewayLimit = 10;
            IWebProxy webProxy = null;
            Func<X509Certificate2, X509Chain, SslPolicyErrors, bool> serverCertificateCustomValidationCallback = (certificate2, x509Chain, sslPolicyErrors) => false;

            HttpMessageHandler handler = CosmosHttpClientCore.CreateHttpClientHandlerHelper(gatewayLimit, webProxy, serverCertificateCustomValidationCallback);

            Assert.AreEqual(Type.GetType("System.Net.Http.HttpClientHandler, System.Net.Http"), handler.GetType());
            HttpClientHandler clientHandler = (HttpClientHandler)handler;

            Assert.AreEqual(webProxy, clientHandler.Proxy);
            Assert.AreEqual(gatewayLimit, clientHandler.MaxConnectionsPerServer);

            //Create cert for test
            X509Certificate2 x509Certificate2 = new CertificateRequest("cn=www.test", ECDsa.Create(), HashAlgorithmName.SHA256).CreateSelfSigned(DateTime.Now, DateTime.Now.AddYears(1));
            X509Chain x509Chain = new X509Chain();
            SslPolicyErrors sslPolicyErrors = new SslPolicyErrors();
            Assert.IsFalse(clientHandler.ServerCertificateCustomValidationCallback.Invoke(new HttpRequestMessage(), x509Certificate2, x509Chain, sslPolicyErrors));
        }

        [TestMethod]
        public void CreateSocketsHttpHandlerRespectsEnvironmentVariableOverrides()
        {
            int customPingDelay = 60;
            int customPingTimeout = 10;

            try
            {
                Environment.SetEnvironmentVariable(
                    ConfigurationManager.Http2KeepAlivePingDelayInSeconds,
                    customPingDelay.ToString());
                Environment.SetEnvironmentVariable(
                    ConfigurationManager.Http2KeepAlivePingTimeoutInSeconds,
                    customPingTimeout.ToString());

                HttpMessageHandler handler = CosmosHttpClientCore.CreateSocketsHttpHandlerHelper(
                    gatewayModeMaxConnectionLimit: 10,
                    webProxy: null,
                    serverCertificateCustomValidationCallback: null);

                SocketsHttpHandler socketsHandler = (SocketsHttpHandler)handler;

                Assert.AreEqual(TimeSpan.FromSeconds(customPingDelay), socketsHandler.KeepAlivePingDelay,
                    "KeepAlivePingDelay should respect environment variable override");
                Assert.AreEqual(TimeSpan.FromSeconds(customPingTimeout), socketsHandler.KeepAlivePingTimeout,
                    "KeepAlivePingTimeout should respect environment variable override");
                Assert.AreEqual(HttpKeepAlivePingPolicy.Always, socketsHandler.KeepAlivePingPolicy,
                    "KeepAlivePingPolicy should always be Always regardless of environment variables");
            }
            finally
            {
                Environment.SetEnvironmentVariable(
                    ConfigurationManager.Http2KeepAlivePingDelayInSeconds,
                    null);
                Environment.SetEnvironmentVariable(
                    ConfigurationManager.Http2KeepAlivePingTimeoutInSeconds,
                    null);
            }
        }

        [TestMethod]
        public async Task HttpTimeoutPolicyForThinClientOn503TestAsync()
        {

            async Task TestScenarioAsync(HttpMethod method, ResourceType resourceType, OperationType operationType, HttpTimeoutPolicy timeoutPolicy, Type expectedException, int expectedNumberOfRetrys)
            {
                int count = 0;
                Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    count++;

                    throw new OperationCanceledException("API with exception");

                }

                DocumentClientEventSource eventSource = DocumentClientEventSource.Instance;
                HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
                using CosmosHttpClient cosmoshttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

                try
                {
                    using (ITrace trace = Trace.GetRootTrace(nameof(NoRetryOnNoRetryPolicyTestAsync)))
                    {
                        HttpResponseMessage responseMessage1 = await cosmoshttpClient.SendHttpAsync(() =>
                        new ValueTask<HttpRequestMessage>(
                            result: new HttpRequestMessage(method, new Uri("http://localhost"))),
                            resourceType: resourceType,
                            timeoutPolicy: timeoutPolicy,
                            clientSideRequestStatistics: new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                            cancellationToken: default,
                            documentServiceRequest: CreateDocumentServiceRequestByOperation(resourceType, operationType));
                    }
                }
                catch (Exception e)
                {
                    Assert.AreEqual(expectedNumberOfRetrys, count, "Should retry 3 times for read methods, for writes should only be tried once");
                    Assert.AreEqual(e.GetType(), expectedException);

                    if (e.GetType() == typeof(CosmosException))
                    {
                        CosmosException cosmosException = (CosmosException)e;
                        Assert.AreEqual(cosmosException.StatusCode, System.Net.HttpStatusCode.ServiceUnavailable);
                        Assert.AreEqual((int)cosmosException.SubStatusCode, (int)SubStatusCodes.TransportGenerated503);

                        Assert.IsNotNull(cosmosException.Trace);
                        Assert.AreNotEqual(cosmosException.Trace, NoOpTrace.Singleton);
                    }
                }

            }

            //Data plane read
            await TestScenarioAsync(
                method: HttpMethod.Get,
                resourceType: ResourceType.Document,
                operationType: OperationType.Read,
                timeoutPolicy: HttpTimeoutPolicy.GetTimeoutPolicy(
                    documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Read),
                    isPartitionLevelFailoverEnabled: false,
                    isThinClientEnabled: true),
                expectedException: typeof(CosmosException),
                expectedNumberOfRetrys: 3);

            //Data plane query
            await TestScenarioAsync(
                method: HttpMethod.Get,
                resourceType: ResourceType.Document,
                operationType: OperationType.Read,
                timeoutPolicy: HttpTimeoutPolicy.GetTimeoutPolicy(
                    documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Query),
                    isPartitionLevelFailoverEnabled: false,
                    isThinClientEnabled: true),
                expectedException: typeof(CosmosException),
                expectedNumberOfRetrys: 3);

            ////Data plane write
            await TestScenarioAsync(
                method: HttpMethod.Post,
                resourceType: ResourceType.Document,
                operationType: OperationType.Upsert,
                timeoutPolicy: HttpTimeoutPolicy.GetTimeoutPolicy(
                    documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Create),
                    isPartitionLevelFailoverEnabled: false,
                    isThinClientEnabled: true),
                expectedException: typeof(CosmosException),
                expectedNumberOfRetrys: 1);

            ////Meta data read
            await TestScenarioAsync(
                method: HttpMethod.Get,
                resourceType: ResourceType.Database,
                operationType: OperationType.Read,
                timeoutPolicy: HttpTimeoutPolicy.GetTimeoutPolicy(
                    documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(ResourceType.Database, OperationType.Read),
                    isPartitionLevelFailoverEnabled: false,
                    isThinClientEnabled: true),
                expectedException: typeof(CosmosException),
                expectedNumberOfRetrys: 3);
        }

        [TestMethod]
        public void HttpTimeoutPolicyForParitionFailoverForQueries()
        {
            HttpTimeoutPolicy httpTimeoutPolicyForQuery = HttpTimeoutPolicy.GetTimeoutPolicy(
                    documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Query),
                    isPartitionLevelFailoverEnabled: true,
                    isThinClientEnabled: false);
            IEnumerator<(TimeSpan requestTimeout, TimeSpan delayForNextRequest)> availableRetries = httpTimeoutPolicyForQuery.GetTimeoutEnumerator();

            int count = 0;
            while (availableRetries.MoveNext())
            {
                if (count <= 1)
                {
                    Assert.AreEqual(new TimeSpan(0,0,6), availableRetries.Current.requestTimeout);
                }
                else if (count == 2)
                {
                    Assert.AreEqual(new TimeSpan(0, 0, 10), availableRetries.Current.requestTimeout);
                }
                count++;
            }
        }

        [TestMethod]
        public void HttpTimeoutPolicyForParitionFailoverForReads()
        {
            HttpTimeoutPolicy httpTimeoutPolicyForPointReads = HttpTimeoutPolicy.GetTimeoutPolicy(
                    documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Read),
                    isPartitionLevelFailoverEnabled: true,
                    isThinClientEnabled: false);
            IEnumerator<(TimeSpan requestTimeout, TimeSpan delayForNextRequest)> availableRetries = httpTimeoutPolicyForPointReads.GetTimeoutEnumerator();

            int count = 0;
            while (availableRetries.MoveNext())
            {
                if (count <= 1)
                {
                    Assert.AreEqual(new TimeSpan(0, 0, 6), availableRetries.Current.requestTimeout);
                }
                else if (count == 2)
                {
                    Assert.AreEqual(new TimeSpan(0, 0, 10), availableRetries.Current.requestTimeout);
                }
                count++;
            }
        }

        [TestMethod]
        public void HttpTimeoutPolicyWhenThinClientEnabledForPointReads()
        {
            HttpTimeoutPolicy httpTimeoutPolicyForPointReads = HttpTimeoutPolicy.GetTimeoutPolicy(
                    documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Read),
                    isPartitionLevelFailoverEnabled: false,
                    isThinClientEnabled: true);
            IEnumerator<(TimeSpan requestTimeout, TimeSpan delayForNextRequest)> availableRetries = httpTimeoutPolicyForPointReads.GetTimeoutEnumerator();

            int count = 0;
            while (availableRetries.MoveNext())
            {
                if (count <= 1)
                {
                    Assert.AreEqual(new TimeSpan(0, 0, 6), availableRetries.Current.requestTimeout);
                }
                else if (count == 2)
                {
                    Assert.AreEqual(new TimeSpan(0, 0, 10), availableRetries.Current.requestTimeout);
                }
                count++;
            }
        }

        [TestMethod]
        public void HttpTimeoutPolicyWhenThinClientEnabledForNonPointReads()
        {
            HttpTimeoutPolicy httpTimeoutPolicyForQuery = HttpTimeoutPolicy.GetTimeoutPolicy(
                    documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Query),
                    isPartitionLevelFailoverEnabled: false,
                    isThinClientEnabled: true);
            IEnumerator<(TimeSpan requestTimeout, TimeSpan delayForNextRequest)> availableRetries = httpTimeoutPolicyForQuery.GetTimeoutEnumerator();

            int count = 0;
            while (availableRetries.MoveNext())
            {
                if (count <= 1)
                {
                    Assert.AreEqual(new TimeSpan(0, 0, 6), availableRetries.Current.requestTimeout);
                }
                else if (count == 2)
                {
                    Assert.AreEqual(new TimeSpan(0, 0, 10), availableRetries.Current.requestTimeout);
                }
                count++;
            }
        }

        [TestMethod]
        public void HttpTimeoutPolicyForReadDistributedTransaction_ReturnsDefault()
        {
            // Regression guard: read DTX has OperationType.Read on the wire (IsReadOnlyRequest==true)
            // but must not be classified as a metadata read on the control-plane hot path
            // (1s/5s/65s) because /operations/dtc can legitimately take many seconds. The
            // DTX short-circuit in HttpTimeoutPolicy.GetTimeoutPolicy must keep this on the
            // default policy regardless of partition-level failover or thin-client flags.
            HttpTimeoutPolicy defaultPolicy = HttpTimeoutPolicy.GetTimeoutPolicy(
                documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(
                    ResourceType.DistributedTransactionBatch,
                    OperationType.Read),
                isPartitionLevelFailoverEnabled: false,
                isThinClientEnabled: false);
            Assert.AreSame(HttpTimeoutPolicyDefault.Instance, defaultPolicy);

            HttpTimeoutPolicy partitionFailoverPolicy = HttpTimeoutPolicy.GetTimeoutPolicy(
                documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(
                    ResourceType.DistributedTransactionBatch,
                    OperationType.Read),
                isPartitionLevelFailoverEnabled: true,
                isThinClientEnabled: false);
            Assert.AreSame(HttpTimeoutPolicyDefault.Instance, partitionFailoverPolicy);

            HttpTimeoutPolicy thinClientPolicy = HttpTimeoutPolicy.GetTimeoutPolicy(
                documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(
                    ResourceType.DistributedTransactionBatch,
                    OperationType.Read),
                isPartitionLevelFailoverEnabled: false,
                isThinClientEnabled: true);
            Assert.AreSame(HttpTimeoutPolicyDefault.Instance, thinClientPolicy);
        }

        [TestMethod]
        public void HttpTimeoutPolicyForWriteDistributedTransaction_ReturnsDefault()
        {
            // Symmetric guard: write DTX (CommitDistributedTransaction) must continue to use the
            // default policy in every mode. This was the previous behavior (fallthrough on the
            // non-read, non-data-plane path) and the DTX short-circuit must preserve it.
            HttpTimeoutPolicy defaultPolicy = HttpTimeoutPolicy.GetTimeoutPolicy(
                documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(
                    ResourceType.DistributedTransactionBatch,
                    OperationType.CommitDistributedTransaction),
                isPartitionLevelFailoverEnabled: false,
                isThinClientEnabled: false);
            Assert.AreSame(HttpTimeoutPolicyDefault.Instance, defaultPolicy);

            HttpTimeoutPolicy partitionFailoverPolicy = HttpTimeoutPolicy.GetTimeoutPolicy(
                documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(
                    ResourceType.DistributedTransactionBatch,
                    OperationType.CommitDistributedTransaction),
                isPartitionLevelFailoverEnabled: true,
                isThinClientEnabled: false);
            Assert.AreSame(HttpTimeoutPolicyDefault.Instance, partitionFailoverPolicy);

            HttpTimeoutPolicy thinClientPolicy = HttpTimeoutPolicy.GetTimeoutPolicy(
                documentServiceRequest: CosmosHttpClientCoreTests.CreateDocumentServiceRequestByOperation(
                    ResourceType.DistributedTransactionBatch,
                    OperationType.CommitDistributedTransaction),
                isPartitionLevelFailoverEnabled: false,
                isThinClientEnabled: true);
            Assert.AreSame(HttpTimeoutPolicyDefault.Instance, thinClientPolicy);
        }

        [DataTestMethod]
        [DataRow("GET", 1, 1)]
        [DataRow("POST", 2, 0)]
        public async Task ThinClientRetriableResponsesAreDisposedBeforeRetryAsync(
            string httpMethod,
            int versionMajor,
            int versionMinor)
        {
            // Observe disposal at the next send, not just after the loop returns.
            // Both rows are in-memory; real HTTP/2 characterization remains tracked in #5996.
            List<string> journal = new List<string>();
            List<DisposeTrackingContent> droppedResponseContents = new List<DisposeTrackingContent>();
            DisposeTrackingContent firstContent = new DisposeTrackingContent(onDisposed: () => journal.Add("Dispose1"));
            DisposeTrackingContent secondContent = new DisposeTrackingContent(onDisposed: () => journal.Add("Dispose2"));
            DisposeTrackingContent successContent = new DisposeTrackingContent("ok", () => journal.Add("Dispose3"));
            using HttpResponseMessage firstResponse = new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = firstContent };
            using HttpResponseMessage secondResponse = new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = secondContent };
            using HttpResponseMessage successResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = successContent };
            using HttpResponseMessage recoveryResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("recovered") };
            bool allowRecovery = false;
            int count = 0;
            Task<HttpResponseMessage> sendFunc(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                count++;
                journal.Add($"Send{count}");
                Assert.AreEqual(httpMethod, request.Method.Method);
                Assert.AreEqual(new Version(versionMajor, versionMinor), request.Version);
                foreach (DisposeTrackingContent content in droppedResponseContents)
                {
                    Assert.IsTrue(content.IsDisposed, "Previous response disposal must complete before the next dispatch.");
                }

                if (count <= 2)
                {
                    DisposeTrackingContent content = count == 1 ? firstContent : secondContent;
                    droppedResponseContents.Add(content);
                    return Task.FromResult(count == 1 ? firstResponse : secondResponse);
                }

                if (count == 3)
                {
                    return Task.FromResult(successResponse);
                }

                if (count == 4 && allowRecovery)
                {
                    return Task.FromResult(recoveryResponse);
                }

                throw new AssertFailedException("Unexpected HTTP dispatch.");
            }

            using DocumentServiceRequest documentServiceRequest = CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Read);
            HttpTimeoutPolicy thinClientPolicy = HttpTimeoutPolicy.GetTimeoutPolicy(
                documentServiceRequest: documentServiceRequest,
                isPartitionLevelFailoverEnabled: false,
                isThinClientEnabled: true);

            HttpMessageHandler messageHandler = new MockMessageHandler(sendFunc);
            using CosmosHttpClient cosmosHttpClient = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(messageHandler));

            string diagnostics;
            IReadOnlyList<ClientSideRequestStatisticsTraceDatum.HttpResponseStatistics> recordedStatistics;
            using (ITrace trace = Trace.GetRootTrace(nameof(ThinClientRetriableResponsesAreDisposedBeforeRetryAsync)))
            {
                ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);
                HttpResponseMessage responseMessage = await cosmosHttpClient.SendHttpAsync(() =>
                    new ValueTask<HttpRequestMessage>(
                        result: new HttpRequestMessage(new HttpMethod(httpMethod), new Uri("http://localhost"))
                        {
                            Version = new Version(versionMajor, versionMinor)
                        }),
                    resourceType: ResourceType.Document,
                    timeoutPolicy: thinClientPolicy,
                    clientSideRequestStatistics: datum,
                    cancellationToken: default,
                    documentServiceRequest: documentServiceRequest);

                Assert.AreEqual(HttpStatusCode.OK, responseMessage.StatusCode);
                Assert.AreSame(successResponse, responseMessage);
                Assert.IsFalse(successContent.IsDisposed, "The terminal response remains caller-owned.");
                Assert.AreEqual("ok", await responseMessage.Content.ReadAsStringAsync());
                journal.Add("Return200");

                // The dropped 408 responses were disposed before each retry, but the diagnostics still
                // hold a reference to them (RecordHttpResponse stored each one). Serializing the trace
                // runs the production diagnostics path (TraceJsonWriter reads StatusCode / ReasonPhrase
                // on every recorded response) over those now-disposed responses. This asserts the
                // disposal added by this fix stays dispose-safe for diagnostics - the actual risk of
                // disposing a still-referenced response - rather than only proving the
                // response was disposed.
                trace.AddDatum("stats", datum);
                diagnostics = new CosmosTraceDiagnostics(trace).ToString();
                recordedStatistics = datum.HttpResponseStatisticsList;
            }

            Assert.AreEqual(3, count);
            CollectionAssert.AreEqual(
                new[] { "Send1", "Dispose1", "Send2", "Dispose2", "Send3", "Return200" },
                journal);
            Assert.AreEqual(2, droppedResponseContents.Count, "Two 408 responses should be produced before success.");
            foreach (DisposeTrackingContent content in droppedResponseContents)
            {
                Assert.IsTrue(content.IsDisposed, "Dropped retriable (408) response should be disposed before the retry.");
            }

            // The disposed 408 responses still serialize their status into diagnostics without throwing
            // ObjectDisposedException, proving the retriable-response disposal does not corrupt diagnostics.
            StringAssert.Contains(diagnostics, HttpStatusCode.RequestTimeout.ToString());

            // Diagnostics is not the only consumer that outlives the disposal. The OpenTelemetry network
            // metrics path is the one that actually reads .Content on a recorded response
            // (CosmosDbMeterUtil.GetNetworkMetricsValues -> GetPayloadSize), which is what the comment in
            // CosmosHttpClientCore.SendHttpHelperAsync claims is safe because GetPayloadSize swallows
            // ObjectDisposedException. The 408 content deliberately reports no Content-Length, so the
            // eagerly captured HttpResponseStatistics.ResponseContentLength is null and the metrics path is
            // forced down that guarded fallback instead of using the cached value.
            foreach (DisposeTrackingContent content in droppedResponseContents)
            {
                Assert.ThrowsException<ObjectDisposedException>(
                    () => { _ = content.Headers.ContentLength; },
                    "Reading Content-Length on the disposed 408 content must throw, otherwise this test would " +
                    "not be exercising the ObjectDisposedException guard in CosmosDbMeterUtil.GetPayloadSize.");
            }

            List<ClientSideRequestStatisticsTraceDatum.HttpResponseStatistics> retriedStatistics = recordedStatistics
                .Where(stat => stat.HttpResponseMessage?.StatusCode == HttpStatusCode.RequestTimeout)
                .ToList();
            Assert.AreEqual(2, retriedStatistics.Count, "Both dropped 408 attempts should be recorded in diagnostics.");

            foreach (ClientSideRequestStatisticsTraceDatum.HttpResponseStatistics stat in retriedStatistics)
            {
                Assert.IsNull(
                    stat.ResponseContentLength,
                    "The 408 content reports no Content-Length, so the metrics path must fall back to reading the disposed content.");

                // Would throw ObjectDisposedException if the guard in GetPayloadSize were ever removed.
                NetworkMetricData metricData = CosmosDbMeterUtil.GetNetworkMetricsValues(stat);

                Assert.IsNotNull(metricData.ResponseBodySize);
                Assert.AreEqual(0L, metricData.ResponseBodySize.Value, "The guarded fallback should report a 0 byte body for a disposed response.");
            }

            allowRecovery = true;
            HttpResponseMessage recoveredResponse = await cosmosHttpClient.SendHttpAsync(
                () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(new HttpMethod(httpMethod), new Uri("http://localhost"))
                {
                    Version = new Version(versionMajor, versionMinor)
                }),
                resourceType: ResourceType.Document,
                timeoutPolicy: thinClientPolicy,
                clientSideRequestStatistics: null,
                cancellationToken: default,
                documentServiceRequest: documentServiceRequest);
            Assert.AreSame(recoveryResponse, recoveredResponse);
            Assert.AreEqual("recovered", await recoveredResponse.Content.ReadAsStringAsync());
            Assert.AreEqual(4, count, "Dropped-response cleanup must leave the shared transport usable.");
            Assert.IsFalse(successContent.IsDisposed);
            CollectionAssert.AreEqual(
                new[] { "Send1", "Dispose1", "Send2", "Dispose2", "Send3", "Return200", "Send4" },
                journal);
        }

        [TestMethod]
        public async Task RetryDisposal_ExhaustedFinalResponseRemainsCallerOwnedAsync()
        {
            List<string> journal = new List<string>();
            DisposeTrackingContent firstContent = new DisposeTrackingContent(onDisposed: () => journal.Add("Dispose1"));
            DisposeTrackingContent secondContent = new DisposeTrackingContent(onDisposed: () => journal.Add("Dispose2"));
            DisposeTrackingContent finalContent = new DisposeTrackingContent("final timeout", () => journal.Add("Dispose3"));
            using HttpResponseMessage firstResponse = new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = firstContent };
            using HttpResponseMessage secondResponse = new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = secondContent };
            using HttpResponseMessage finalResponse = new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = finalContent };
            HttpResponseMessage[] responses = { firstResponse, secondResponse, finalResponse };
            DisposeTrackingContent[] contents = { firstContent, secondContent, finalContent };
            int count = 0;
            Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                count++;
                journal.Add($"Send{count}");
                Assert.IsTrue(count <= responses.Length, "Exhaustion must not dispatch a fourth attempt.");
                for (int i = 0; i < count - 1; i++)
                {
                    Assert.IsTrue(contents[i].IsDisposed, "Previous response disposal must complete before the next dispatch.");
                }

                return Task.FromResult(responses[count - 1]);
            }

            using DocumentServiceRequest request = CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Read);
            HttpTimeoutPolicy policy = HttpTimeoutPolicy.GetTimeoutPolicy(request, isThinClientEnabled: true);
            using CosmosHttpClient client = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(new MockMessageHandler(SendAsync)));
            using ITrace trace = Trace.GetRootTrace(nameof(RetryDisposal_ExhaustedFinalResponseRemainsCallerOwnedAsync));
            HttpResponseMessage response = await client.SendHttpAsync(
                () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Post, "http://localhost") { Version = new Version(2, 0) }),
                ResourceType.Document,
                policy,
                new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                default,
                request);

            journal.Add("Return408");
            Assert.AreEqual(3, count);
            Assert.AreSame(finalResponse, response);
            Assert.AreEqual(HttpStatusCode.RequestTimeout, response.StatusCode);
            Assert.IsFalse(finalContent.IsDisposed, "Exhaustion must return the final response without disposing it.");
            Assert.AreEqual("final timeout", await response.Content.ReadAsStringAsync());
            CollectionAssert.AreEqual(
                new[] { "Send1", "Dispose1", "Send2", "Dispose2", "Send3", "Return408" },
                journal);

            response.Dispose();
            Assert.IsTrue(finalContent.IsDisposed);
            CollectionAssert.AreEqual(
                new[] { "Send1", "Dispose1", "Send2", "Dispose2", "Send3", "Return408", "Dispose3" },
                journal);
        }

        [DataTestMethod]
        [DataRow(false, false, HttpStatusCode.RequestTimeout)]
        [DataRow(true, true, HttpStatusCode.RequestTimeout)]
        [DataRow(true, false, HttpStatusCode.InternalServerError)]
        public async Task RetryDisposal_NonRetriableResponseRemainsCallerOwnedAsync(
            bool isThinClientEnabled,
            bool isWrite,
            HttpStatusCode statusCode)
        {
            List<string> journal = new List<string>();
            DisposeTrackingContent content = new DisposeTrackingContent("terminal response", () => journal.Add("Dispose1"));
            using HttpResponseMessage terminalResponse = new HttpResponseMessage(statusCode) { Content = content };
            int count = 0;
            Task<HttpResponseMessage> SendAsync(HttpRequestMessage httpRequest, CancellationToken cancellationToken)
            {
                count++;
                journal.Add($"Send{count}");
                Assert.AreEqual(1, count, "A nonretryable response must not dispatch another attempt.");
                return Task.FromResult(terminalResponse);
            }

            using DocumentServiceRequest request = CreateDocumentServiceRequestByOperation(
                ResourceType.Document,
                isWrite ? OperationType.Create : OperationType.Read);
            HttpTimeoutPolicy policy = HttpTimeoutPolicy.GetTimeoutPolicy(
                request,
                isPartitionLevelFailoverEnabled: false,
                isThinClientEnabled: isThinClientEnabled);
            using CosmosHttpClient client = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(new MockMessageHandler(SendAsync)));
            using ITrace trace = Trace.GetRootTrace(nameof(RetryDisposal_NonRetriableResponseRemainsCallerOwnedAsync));
            HttpResponseMessage response = await client.SendHttpAsync(
                () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(isThinClientEnabled ? HttpMethod.Post : HttpMethod.Get, "http://localhost")),
                ResourceType.Document,
                policy,
                new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                default,
                request);

            journal.Add("Return");
            Assert.AreEqual(1, count);
            Assert.AreSame(terminalResponse, response);
            Assert.AreEqual(statusCode, response.StatusCode);
            Assert.IsFalse(content.IsDisposed);
            Assert.AreEqual("terminal response", await response.Content.ReadAsStringAsync());
            CollectionAssert.AreEqual(new[] { "Send1", "Return" }, journal);

            response.Dispose();
            Assert.IsTrue(content.IsDisposed);
            CollectionAssert.AreEqual(new[] { "Send1", "Return", "Dispose1" }, journal);
        }

        [TestMethod]
        public async Task RetryDisposal_PreCancelledCallerDoesNotDispatchAsync()
        {
            using CancellationTokenSource callerCancellation = new CancellationTokenSource();
            callerCancellation.Cancel();
            int factoryCount = 0;
            int sendCount = 0;
            using HttpResponseMessage unexpectedResponse = new HttpResponseMessage(HttpStatusCode.OK);
            Task<HttpResponseMessage> SendAsync(HttpRequestMessage httpRequest, CancellationToken cancellationToken)
            {
                sendCount++;
                return Task.FromResult(unexpectedResponse);
            }

            using DocumentServiceRequest request = CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Read);
            HttpTimeoutPolicy policy = HttpTimeoutPolicy.GetTimeoutPolicy(request, isThinClientEnabled: true);
            using CosmosHttpClient client = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(new MockMessageHandler(SendAsync)));
            using ITrace trace = Trace.GetRootTrace(nameof(RetryDisposal_PreCancelledCallerDoesNotDispatchAsync));
            OperationCanceledException exception = await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                () => client.SendHttpAsync(
                    () =>
                    {
                        factoryCount++;
                        return new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Post, "http://localhost"));
                    },
                    ResourceType.Document,
                    policy,
                    new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                    callerCancellation.Token,
                    request));

            Assert.AreEqual(callerCancellation.Token, exception.CancellationToken);
            Assert.AreEqual(0, factoryCount);
            Assert.AreEqual(0, sendCount);
        }

        [TestMethod]
        public async Task RetryDisposal_CancellationAfterDropDoesNotSendAgainAsync()
        {
            using CancellationTokenSource callerCancellation = new CancellationTokenSource();
            List<string> journal = new List<string>();
            DisposeTrackingContent content = new DisposeTrackingContent(onDisposed: () =>
            {
                journal.Add("Dispose1");
                callerCancellation.Cancel();
                journal.Add("Cancel");
            });
            using HttpResponseMessage firstResponse = new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = content };
            using HttpResponseMessage recoveryResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("recovered") };
            int factoryCount = 0;
            int sendCount = 0;
            bool allowRecovery = false;
            Task<HttpResponseMessage> SendAsync(HttpRequestMessage httpRequest, CancellationToken cancellationToken)
            {
                sendCount++;
                journal.Add($"Send{sendCount}");
                if (sendCount == 1)
                {
                    return Task.FromResult(firstResponse);
                }

                Assert.IsTrue(allowRecovery, "Caller cancellation after disposal must prevent the next send.");
                Assert.AreEqual(2, sendCount);
                Assert.IsTrue(content.IsDisposed);
                return Task.FromResult(recoveryResponse);
            }

            using DocumentServiceRequest request = CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Read);
            HttpTimeoutPolicy policy = HttpTimeoutPolicy.GetTimeoutPolicy(request, isThinClientEnabled: true);
            using CosmosHttpClient client = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(new MockMessageHandler(SendAsync)));
            using ITrace trace = Trace.GetRootTrace(nameof(RetryDisposal_CancellationAfterDropDoesNotSendAgainAsync));
            ClientSideRequestStatisticsTraceDatum statistics = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);
            OperationCanceledException exception = await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                () => client.SendHttpAsync(
                    () =>
                    {
                        factoryCount++;
                        return new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Post, "http://localhost"));
                    },
                    ResourceType.Document,
                    policy,
                    statistics,
                    callerCancellation.Token,
                    request));

            journal.Add("Cancelled");
            Assert.AreEqual(callerCancellation.Token, exception.CancellationToken);
            Assert.AreEqual(1, factoryCount);
            Assert.AreEqual(1, sendCount);
            Assert.IsTrue(content.IsDisposed);
            CollectionAssert.AreEqual(new[] { "Send1", "Dispose1", "Cancel", "Cancelled" }, journal);

            allowRecovery = true;
            HttpResponseMessage recoveredResponse = await client.SendHttpAsync(
                () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Post, "http://localhost")),
                ResourceType.Document,
                policy,
                clientSideRequestStatistics: null,
                cancellationToken: default,
                documentServiceRequest: request);
            Assert.AreSame(recoveryResponse, recoveredResponse);
            Assert.AreEqual("recovered", await recoveredResponse.Content.ReadAsStringAsync());
            Assert.AreEqual(2, sendCount);
            CollectionAssert.AreEqual(new[] { "Send1", "Dispose1", "Cancel", "Cancelled", "Send2" }, journal);
        }

        [TestMethod]
        public async Task RetryDisposal_NextSendFailurePreservesEarlierDisposalAsync()
        {
            List<string> journal = new List<string>();
            DisposeTrackingContent content = new DisposeTrackingContent(onDisposed: () => journal.Add("Dispose1"));
            using HttpResponseMessage firstResponse = new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = content };
            using HttpResponseMessage recoveryResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("recovered") };
            InvalidOperationException sentinel = new InvalidOperationException("Injected next-send failure.");
            int count = 0;
            bool allowRecovery = false;
            Task<HttpResponseMessage> SendAsync(HttpRequestMessage httpRequest, CancellationToken cancellationToken)
            {
                count++;
                journal.Add($"Send{count}");
                if (count == 1)
                {
                    return Task.FromResult(firstResponse);
                }

                Assert.IsTrue(content.IsDisposed, "The earlier response must already be disposed when the next send fails.");
                if (count == 2)
                {
                    journal.Add("ThrowSentinel");
                    throw sentinel;
                }

                Assert.IsTrue(allowRecovery);
                Assert.AreEqual(3, count);
                return Task.FromResult(recoveryResponse);
            }

            using DocumentServiceRequest request = CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Read);
            HttpTimeoutPolicy policy = HttpTimeoutPolicy.GetTimeoutPolicy(request, isThinClientEnabled: true);
            using CosmosHttpClient client = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(new MockMessageHandler(SendAsync)));
            using ITrace trace = Trace.GetRootTrace(nameof(RetryDisposal_NextSendFailurePreservesEarlierDisposalAsync));
            ClientSideRequestStatisticsTraceDatum statistics = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);
            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => client.SendHttpAsync(
                    () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Post, "http://localhost")),
                    ResourceType.Document,
                    policy,
                    statistics,
                    default,
                    request));

            journal.Add("Faulted");
            Assert.AreSame(sentinel, exception);
            Assert.AreEqual(2, count);
            Assert.IsTrue(content.IsDisposed);
            Assert.AreSame(firstResponse, statistics.HttpResponseStatisticsList[0].HttpResponseMessage);
            trace.AddDatum("stats", statistics);
            StringAssert.Contains(new CosmosTraceDiagnostics(trace).ToString(), HttpStatusCode.RequestTimeout.ToString());
            CollectionAssert.AreEqual(
                new[] { "Send1", "Dispose1", "Send2", "ThrowSentinel", "Faulted" },
                journal);

            allowRecovery = true;
            HttpResponseMessage recoveredResponse = await client.SendHttpAsync(
                () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Post, "http://localhost")),
                ResourceType.Document,
                policy,
                clientSideRequestStatistics: null,
                cancellationToken: default,
                documentServiceRequest: request);
            Assert.AreSame(recoveryResponse, recoveredResponse);
            Assert.AreEqual("recovered", await recoveredResponse.Content.ReadAsStringAsync());
            Assert.AreEqual(3, count);
            CollectionAssert.AreEqual(
                new[] { "Send1", "Dispose1", "Send2", "ThrowSentinel", "Faulted", "Send3" },
                journal);
        }

        [TestMethod]
        public async Task RetryDisposal_MetadataResponseIsDisposedBeforeNextSendAsync()
        {
            List<string> journal = new List<string>();
            DisposeTrackingContent firstContent = new DisposeTrackingContent(onDisposed: () => journal.Add("Dispose1"));
            DisposeTrackingContent finalContent = new DisposeTrackingContent("metadata", () => journal.Add("Dispose2"));
            using HttpResponseMessage firstResponse = new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = firstContent };
            using HttpResponseMessage finalResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = finalContent };
            int count = 0;
            Task<HttpResponseMessage> SendAsync(HttpRequestMessage httpRequest, CancellationToken cancellationToken)
            {
                count++;
                journal.Add($"Send{count}");
                if (count == 1)
                {
                    return Task.FromResult(firstResponse);
                }

                Assert.AreEqual(2, count);
                Assert.IsTrue(firstContent.IsDisposed, "Metadata retries share the same response-disposal boundary.");
                return Task.FromResult(finalResponse);
            }

            using DocumentServiceRequest request = CreateDocumentServiceRequestByOperation(ResourceType.Database, OperationType.Read);
            HttpTimeoutPolicy policy = HttpTimeoutPolicy.GetTimeoutPolicy(request, isThinClientEnabled: false);
            Assert.AreSame(HttpTimeoutPolicyControlPlaneRetriableHotPath.InstanceShouldThrow503OnTimeout, policy);
            using CosmosHttpClient client = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(new MockMessageHandler(SendAsync)));
            using ITrace trace = Trace.GetRootTrace(nameof(RetryDisposal_MetadataResponseIsDisposedBeforeNextSendAsync));
            HttpResponseMessage response = await client.SendHttpAsync(
                () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Get, "http://localhost")),
                ResourceType.Database,
                policy,
                new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                default,
                request);

            journal.Add("Return200");
            Assert.AreEqual(2, count);
            Assert.AreSame(finalResponse, response);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsFalse(finalContent.IsDisposed);
            Assert.AreEqual("metadata", await response.Content.ReadAsStringAsync());
            CollectionAssert.AreEqual(new[] { "Send1", "Dispose1", "Send2", "Return200" }, journal);
        }

        [TestMethod]
        public async Task SendHttpAsync_CancelsPromptlyDuringRetryDelayAsync()
        {
            int sendCount = 0;
            TaskCompletionSource<bool> firstAttemptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<HttpResponseMessage> SendAsync(HttpRequestMessage httpRequest, CancellationToken cancellationToken)
            {
                sendCount++;
                firstAttemptStarted.TrySetResult(true);
                throw new HttpRequestException("simulated transient failure");
            }

            using DocumentServiceRequest request = CreateDocumentServiceRequestByOperation(ResourceType.Document, OperationType.Read);
            HttpTimeoutPolicy policy = new LongDelayRetryTimeoutPolicy(TimeSpan.FromSeconds(15));
            using CosmosHttpClient client = MockCosmosUtil.CreateCosmosHttpClient(() => new HttpClient(new MockMessageHandler(SendAsync)));
            using ITrace trace = Trace.GetRootTrace(nameof(SendHttpAsync_CancelsPromptlyDuringRetryDelayAsync));
            using CancellationTokenSource cts = new CancellationTokenSource();

            Task<HttpResponseMessage> sendTask = client.SendHttpAsync(
                () => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Get, "http://localhost")),
                ResourceType.Document,
                policy,
                new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace),
                cts.Token,
                request);

            await firstAttemptStarted.Task;
            await Task.Delay(50);
            cts.Cancel();

            Task completed = await Task.WhenAny(sendTask, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.AreSame(sendTask, completed, "SendHttpAsync should cancel promptly during retry backoff delay.");
            await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => sendTask);
            Assert.AreEqual(1, sendCount);
        }

        private static DocumentServiceRequest CreateDocumentServiceRequestByOperation(
            ResourceType resourceType,
            OperationType operationType)
        {
            string path = $"dbs/dummy_db_id/colls/dummy_ct_id";
            return new DocumentServiceRequest(
                operationType,
                resourceType,
                path,
                body: null,
                AuthorizationTokenType.PrimaryMasterKey,
                headers: null);
        }

        private class MockMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendFunc;

            public MockMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> func)
            {
                this.sendFunc = func;
            }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return await this.sendFunc(request, cancellationToken);
            }
        }

        private sealed class DisposeTrackingContent : HttpContent
        {
            private readonly byte[] payload;
            private readonly Action onDisposed;

            public DisposeTrackingContent(string payload = "", Action onDisposed = null)
            {
                this.payload = Encoding.UTF8.GetBytes(payload);
                this.onDisposed = onDisposed;
            }

            public bool IsDisposed { get; private set; }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                return stream.WriteAsync(this.payload, 0, this.payload.Length);
            }

            protected override bool TryComputeLength(out long length)
            {
                // Report no computable length so the response carries no Content-Length header. That mirrors
                // a chunked / ResponseHeadersRead HTTP/2 response and forces the OpenTelemetry metrics path
                // (CosmosDbMeterUtil.GetNetworkMetricsValues) down its GetPayloadSize fallback, which is the
                // only consumer that reads .Content on a response the retry loop has already disposed.
                length = 0;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing && !this.IsDisposed)
                {
                    this.IsDisposed = true;
                    this.onDisposed?.Invoke();
                }
            }
        }

        private sealed class LongDelayRetryTimeoutPolicy : HttpTimeoutPolicy
        {
            private readonly TimeSpan retryDelay;

            public LongDelayRetryTimeoutPolicy(TimeSpan retryDelay)
            {
                this.retryDelay = retryDelay;
            }

            public override string TimeoutPolicyName => nameof(LongDelayRetryTimeoutPolicy);

            public override int TotalRetryCount => 2;

            public override IEnumerator<(TimeSpan requestTimeout, TimeSpan delayForNextRequest)> GetTimeoutEnumerator()
            {
                yield return (TimeSpan.FromSeconds(5), this.retryDelay);
                yield return (TimeSpan.FromSeconds(5), TimeSpan.Zero);
            }

            public override bool ShouldRetryBasedOnResponse(HttpMethod requestHttpMethod, HttpResponseMessage responseMessage)
            {
                return false;
            }
        }
    }
}
