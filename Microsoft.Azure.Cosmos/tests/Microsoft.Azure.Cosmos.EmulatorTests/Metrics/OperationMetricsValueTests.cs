//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests.Metrics
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics.Metrics;
    using System.Linq;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Telemetry;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    /// <summary>
    /// Validates the values (not only the presence) of operation-level metrics against the SDK responses.
    /// </summary>
    [TestClass]
    public class OperationMetricsValueTests : BaseCosmosClientHelper
    {
        private MeterListener meterListener;

        [TestCleanup]
        public async Task Cleanup()
        {
            this.meterListener?.Dispose();
            await base.TestCleanup();

            CosmosDbOperationMeter.Reset();
            CosmosDbNetworkMeter.Reset();
        }

        [TestMethod]
        public async Task OperationMetrics_RequestChargeAndReturnedRows_MatchResponses()
        {
            await base.TestInit(builder => builder.WithClientTelemetryOptions(new CosmosClientTelemetryOptions()
            {
                DisableDistributedTracing = true,
                IsClientMetricsEnabled = true
            }));

            string containerId = "metrics" + Guid.NewGuid().ToString("N");
            ConcurrentBag<(string Instrument, string Operation, double Value)> measurements = new ConcurrentBag<(string, string, double)>();

            this.meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == CosmosDbClientMetrics.OperationMetrics.MeterName
                        && (instrument.Name == CosmosDbClientMetrics.OperationMetrics.Name.RequestCharge
                            || instrument.Name == CosmosDbClientMetrics.OperationMetrics.Name.RowCount))
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };

            void Capture(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object>> tags)
            {
                bool isTestContainer = false;
                string operation = null;
                foreach (KeyValuePair<string, object> tag in tags)
                {
                    if (tag.Value is string s && s == containerId)
                    {
                        isTestContainer = true;
                    }

                    if (tag.Key == OpenTelemetryAttributeKeys.DbOperation)
                    {
                        operation = tag.Value?.ToString();
                    }
                }

                if (isTestContainer)
                {
                    measurements.Add((instrument.Name, operation, value));
                }
            }

            this.meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => Capture(instrument, value, tags));
            this.meterListener.SetMeasurementEventCallback<int>((instrument, value, tags, state) => Capture(instrument, value, tags));

            // Start listening only after container creation so only the item operations below are measured.
            Container container = await this.database.CreateContainerAsync(containerId, "/pk");
            this.meterListener.Start();

            const string partitionKey = "metrics-pk";
            double expectedRequestCharge = 0;
            for (int i = 0; i < 3; i++)
            {
                ToDoActivity item = ToDoActivity.CreateRandomToDoActivity(pk: partitionKey);
                ItemResponse<ToDoActivity> createResponse = await container.CreateItemAsync(item, new PartitionKey(partitionKey));
                expectedRequestCharge += createResponse.RequestCharge;
            }

            int queriedRows = 0;
            using (FeedIterator<ToDoActivity> iterator = container.GetItemQueryIterator<ToDoActivity>(
                "SELECT * FROM c",
                requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey(partitionKey) }))
            {
                while (iterator.HasMoreResults)
                {
                    FeedResponse<ToDoActivity> page = await iterator.ReadNextAsync();
                    expectedRequestCharge += page.RequestCharge;
                    queriedRows += page.Count;
                }
            }

            Assert.AreEqual(3, queriedRows);

            List<(string Instrument, string Operation, double Value)> captured = measurements.ToList();

            double recordedRequestCharge = captured
                .Where(m => m.Instrument == CosmosDbClientMetrics.OperationMetrics.Name.RequestCharge)
                .Sum(m => m.Value);
            Assert.AreEqual(expectedRequestCharge, recordedRequestCharge, 0.001,
                $"request_charge histogram total must equal the sum of response RequestCharge. Captured: {string.Join(", ", captured)}");

            List<(string Instrument, string Operation, double Value)> queryRowMeasurements = captured
                .Where(m => m.Instrument == CosmosDbClientMetrics.OperationMetrics.Name.RowCount
                    && m.Operation == Telemetry.OpenTelemetry.OpenTelemetryConstants.Operations.QueryItems)
                .ToList();
            Assert.IsTrue(queryRowMeasurements.Count > 0, $"No returned_rows measurement recorded for the query. Captured: {string.Join(", ", captured)}");
            Assert.AreEqual(3, queryRowMeasurements.Sum(m => m.Value), $"returned_rows must equal the 3 queried items. Captured: {string.Join(", ", captured)}");
        }
    }
}
