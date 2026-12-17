// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Documents.Tests.Rntbd
{
    using System;
    using System.IO;
    using System.Net;
    using System.Net.Security;
    using System.Net.Sockets;
    using System.Security.Authentication;
    using System.Security.Cryptography.X509Certificates;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Test;
    using Microsoft.Azure.Documents.Rntbd;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    [DoNotParallelize]
    public class DirectTransportLifecycleGapTests
    {
        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        [Timeout(45000)]
        public async Task IdleTimer_ClosesIdleConnection_KeepsBusyConnection(bool pendingCall)
        {
            Assert.AreEqual(0, Connection.NumberOfOpenTcpConnections);
            await using SilentRntbdPeer peer = new();
            using TimerPool timers = new(1);
            TaskCompletionSource<bool> closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<StoreResponse> call;
            using (Dispatcher dispatcher = CreateDispatcher(peer, timers, null))
            {
                dispatcher.TestOnConnectionClosed += () => closed.TrySetResult(true);
                await dispatcher.OpenAsync(OpenArguments());
                call = pendingCall ? StartCall(dispatcher, peer.Address) : null;
                if (pendingCall)
                {
                    await peer.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await Task.Delay(TimeSpan.FromSeconds(33));
                    Assert.IsFalse(closed.Task.IsCompleted, "An outstanding call must prevent idle shutdown.");
                    Assert.AreEqual(1, Connection.NumberOfOpenTcpConnections);
                }
                else
                {
                    // Connection adds twice the send/receive detection limits to the idle timer's due time.
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(35));
                }
            }

            if (pendingCall)
            {
                await Assert.ThrowsExceptionAsync<TransportException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
            }

            Assert.AreEqual(0, Connection.NumberOfOpenTcpConnections);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        [Timeout(15000)]
        public async Task ServerClose_NotifiesReadEofOnlyWithoutPendingCalls(bool pendingCall)
        {
            Assert.AreEqual(0, Connection.NumberOfOpenTcpConnections);
            await using SilentRntbdPeer peer = new();
            Mock<IConnectionStateListener> listener = new();
            TaskCompletionSource<bool> notified = new(TaskCreationOptions.RunContinuationsAsynchronously);
            listener.Setup(x => x.OnConnectionEventAsync(
                ConnectionEvent.ReadEof, It.IsAny<DateTime>(), new ServerKey(peer.Address)))
                .Callback(() => notified.TrySetResult(true))
                .Returns(Task.CompletedTask);
            using (Dispatcher dispatcher = CreateDispatcher(peer, null, listener.Object))
            {
                await dispatcher.OpenAsync(OpenArguments());
                Task<StoreResponse> call = pendingCall ? StartCall(dispatcher, peer.Address) : null;
                if (pendingCall)
                {
                    await peer.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }

                peer.CloseConnection();
                if (pendingCall)
                {
                    await Assert.ThrowsExceptionAsync<TransportException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
                }
                else
                {
                    await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }

            listener.Verify(x => x.OnConnectionEventAsync(
                ConnectionEvent.ReadEof, It.IsAny<DateTime>(), new ServerKey(peer.Address)),
                pendingCall ? Times.Never() : Times.Once());
            Assert.AreEqual(0, Connection.NumberOfOpenTcpConnections);
        }

        [TestMethod]
        [Timeout(15000)]
        public async Task Dispose_WithPendingCall_FaultsCallAndClosesSocket()
        {
            using Microsoft.Azure.Cosmos.ActivityScope activity = new(Guid.NewGuid());
            Assert.AreEqual(0, Connection.NumberOfOpenTcpConnections);
            await using SilentRntbdPeer peer = new();
            Microsoft.Azure.Documents.Rntbd.TransportClient.Options options = new(TimeSpan.FromSeconds(30))
            {
                RemoteCertificateValidationCallback = ConnectionTestUtils.SelfSignedForLocalhost,
            };
            using DocumentServiceRequest request = DocumentServiceRequest.Create(
                OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            Task<StoreResponse> call;
            using (Microsoft.Azure.Documents.Rntbd.TransportClient client = new(options))
            {
                call = client.InvokeStoreAsync(
                    new TransportAddressUri(peer.Address), ResourceOperation.ReadDocument, request);
                if (await Task.WhenAny(call, peer.RequestReceived.Task).WaitAsync(TimeSpan.FromSeconds(5)) == call)
                {
                    await call;
                    Assert.Fail("Request unexpectedly completed without a server response.");
                }

                await peer.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual(1, Connection.NumberOfOpenTcpConnections);
            }

            try
            {
                await call.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Fail("Disposing the transport must fault the pending request.");
            }
            catch (Exception exception) when (exception is ObjectDisposedException || exception is DocumentClientException)
            {
                Assert.IsTrue(call.IsFaulted, "Disposal must fault, rather than cancel, the request.");
            }

            Assert.AreEqual(0, Connection.NumberOfOpenTcpConnections);
            await peer.ConnectionClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private static ChannelOpenArguments OpenArguments() => new(
            Guid.NewGuid(), new ChannelOpenTimeline(), TimeSpan.FromSeconds(5),
            PortReuseMode.ReuseUnicastPort, null, RntbdConstants.CallerId.Anonymous);

        private static Dispatcher CreateDispatcher(
            SilentRntbdPeer peer, TimerPool timers, IConnectionStateListener listener) => new(
                peer.Address, new UserAgentContainer(), listener, "127.0.0.1",
                TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(3), timers, TimeSpan.FromSeconds(2),
                false, new ConnectionTestUtils.TestMemoryStreamPool(true), ConnectionTestUtils.SelfSignedForLocalhost,
                null, null, null, null);

        private static async Task<StoreResponse> StartCall(Dispatcher dispatcher, Uri address)
        {
            using ChannelCallArguments arguments = new(Guid.NewGuid())
            {
                PreparedCall = new Dispatcher.PrepareCallResult(42, address,
                    new TransportSerialization.SerializedRequest(
                        new BufferProvider.DisposableBuffer(BitConverter.GetBytes(4)), null)),
            };
            return await dispatcher.CallAsync(arguments, new TransportRequestStats());
        }

        private sealed class SilentRntbdPeer : IAsyncDisposable
        {
            private readonly TcpListener listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource cancellation = new();
            private readonly X509Certificate2 certificate = ConnectionTestUtils.CreateTestCertificate();
            private readonly Task processing;
            private TcpClient client;

            public SilentRntbdPeer()
            {
                this.listener.Start();
                this.Address = new Uri($"rntbd://127.0.0.1:{((IPEndPoint)this.listener.LocalEndpoint).Port}/");
                this.processing = this.ProcessAsync();
            }

            public Uri Address { get; }
            public TaskCompletionSource<bool> RequestReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> ConnectionClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void CloseConnection() => this.client.Dispose();

            public async ValueTask DisposeAsync()
            {
                this.cancellation.Cancel();
                this.client?.Dispose();
                this.listener.Stop();
                await this.processing.WaitAsync(TimeSpan.FromSeconds(5));
                this.certificate.Dispose();
                this.cancellation.Dispose();
            }

            private async Task ProcessAsync()
            {
                try
                {
                    this.client = await this.listener.AcceptTcpClientAsync(this.cancellation.Token);
                    using SslStream stream = new(this.client.GetStream(), false);
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = this.certificate,
                        EnabledSslProtocols = SslProtocols.Tls12,
                        ClientCertificateRequired = false,
                    }, this.cancellation.Token);
                    byte[] length = new byte[4];
                    await this.ReadExactlyAsync(stream, length);
                    await this.ReadExactlyAsync(stream, new byte[BitConverter.ToInt32(length, 0) - 4]);
                    // Successful context response: protocol version, server agent/version and idle timeouts.
                    byte[] header = { 80, 0, 0, 0, 200, 0, 0, 0, 30, 121, 250, 12, 27, 144, 235, 75, 183, 147, 109, 226, 65, 159, 160, 243 };
                    byte[] metadata = { 2, 0, 7, 17, 68, 111, 99, 117, 109, 101, 110, 116, 68, 66, 32, 83, 101, 114, 118, 101, 114, 3, 0, 7, 17, 32, 118, 101, 114, 115, 105, 111, 110, 61, 50, 46, 49, 52, 46, 48, 46, 48, 4, 0, 2, 120, 0, 0, 0, 5, 0, 2, 25, 0, 0, 0 };
                    await stream.WriteAsync(header, 0, header.Length, this.cancellation.Token);
                    await stream.WriteAsync(metadata, 0, metadata.Length, this.cancellation.Token);
                    byte[] buffer = new byte[4096];
                    while (await stream.ReadAsync(buffer, 0, buffer.Length, this.cancellation.Token) != 0)
                    {
                        this.RequestReceived.TrySetResult(true);
                    }

                    this.ConnectionClosed.TrySetResult(true);
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException ||
                    exception is ObjectDisposedException ||
                    exception is IOException ||
                    exception is SocketException)
                {
                    this.ConnectionClosed.TrySetResult(true);
                }
            }

            private async Task ReadExactlyAsync(SslStream stream, byte[] buffer)
            {
                int offset = 0;
                while (offset < buffer.Length)
                {
                    int count = await stream.ReadAsync(buffer, offset, buffer.Length - offset, this.cancellation.Token);
                    if (count == 0)
                    {
                        throw new EndOfStreamException();
                    }

                    offset += count;
                }
            }
        }
    }
}
