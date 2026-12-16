# Migrate an encrypted container to client encryption policy version 3

Client encryption policy version 3 makes the integrity check of each encrypted value also cover the value's type. Versions 1 and 2 keep their existing format, and new containers keep using the version you specify, so adopting version 3 is opt-in.

Under versions 1 and 2, values whose type marker is unsupported, or whose decrypted length does not fit their type, are rejected, but a value of one scalar type can still be read back as another scalar type of the same encoded size (for example an integer as a floating-point value). Version 3 rejects these reads.

A container's client encryption policy is immutable. To move existing data from version 1 or 2 to version 3, create a **new container** with a version 3 policy, read the source items through an encryption-enabled client, and write the validated application data through the destination container. Do not copy raw encrypted JSON: the destination must encrypt every value again, including encrypted IDs and partition keys.

This guide describes an **offline migration**. It assumes you can pause writers and keep the source stable until verification is complete.

## Requirements

- A version of `Microsoft.Azure.Cosmos.Encryption` that supports policy version 3, used with a `Microsoft.Azure.Cosmos` version whose `ClientEncryptionPolicy` accepts version 3.
- Update **every** client that reads or writes the destination container before it receives data. Older clients reject version 3 policies.
- A key resolver with access to the keys used by both containers, read access to the source, and write access to the destination.

## 1. Prepare the source and destination

- Inventory the source's partition key paths, unique keys, indexing policy, TTL, and throughput, and preserve the settings your application depends on. Writing an item gives it a new `_ts`, so copying `ttl` unchanged can extend an item's lifetime.
- Take a recoverable backup, pause source writers (including background jobs), and drain in-flight writes. If the source must remain writable, design a separate process that reconciles updates **and deletes**; a single paged scan is not a snapshot.

Create a new, empty destination with a distinct ID. Use `CreateContainerAsync`, not `CreateContainerIfNotExistsAsync`, so a name collision stops the migration instead of reusing a container with an unexpected policy:

```csharp
// database comes from a CosmosClient configured with WithEncryption(...); "orders-key" already exists.
Container source = await database.GetContainer("orders").InitializeEncryptionAsync();

ClientEncryptionIncludedPath customerEmail = new ClientEncryptionIncludedPath
{
    Path = "/customerEmail",
    ClientEncryptionKeyId = "orders-key",
    EncryptionType = EncryptionType.Deterministic,
    EncryptionAlgorithm = DataEncryptionAlgorithm.AeadAes256CbcHmacSha256,
};

ContainerProperties properties = new ContainerProperties("orders-v3", "/tenantId")
{
    ClientEncryptionPolicy = new ClientEncryptionPolicy(new[] { customerEmail }, policyFormatVersion: 3),
};

Container destination = (await database.CreateContainerAsync(properties)).Container;
await destination.InitializeEncryptionAsync();
```

Include **every** field that must stay encrypted; a field missing from the destination policy is written in plaintext. Before copying, read the destination's properties back and check its policy version, included paths, and partition key.

## 2. Copy validated items in pages

Before re-encrypting, reconcile sensitive values with an independently trusted record (for example, the system of record or a verified export). Check each value's type as well as its content; if you cannot establish the intended value and type, stop and resolve the item instead of making an uncertain interpretation permanent.

`ToVerifiedOrder` below is an **application-provided** step. Implement it for your schema: validate against your trusted data, preserve the logical `id` and partition key, and return a new object with all application fields. Omit service-managed fields such as `_rid`, `_self`, `_etag`, `_attachments`, and `_ts`. Do not log plaintext items.

```csharp
using FeedIterator<JObject> iterator = source.GetItemQueryIterator<JObject>(
    "SELECT * FROM c",
    requestOptions: new QueryRequestOptions { MaxItemCount = 100 });

while (iterator.HasMoreResults)
{
    foreach (JObject sourceItem in await iterator.ReadNextAsync())
    {
        Order order = await ToVerifiedOrder(sourceItem);
        await destination.CreateItemAsync(order, new PartitionKey(order.TenantId));
    }
}
```

Use `CreateItemAsync`, not `UpsertItemAsync`, so a conflicting item is not silently overwritten. Keep a protected migration ledger of verified item identities (logical ID **and** partition key). After an interruption or an ambiguous write result, point-read the destination and compare its decrypted fields with the trusted record before marking the item complete.

## 3. Verify and switch over

1. Reconcile source and destination identities and validated application values, not just counts. Exercise point reads and representative equality queries on deterministically encrypted paths through the destination.
2. With writers still paused, switch application configuration and background consumers to the destination. Plan new change feed checkpoints for the destination and account for the events generated by the import.
3. Resume writes only after the destination passes verification. Keep the source read-only and retain its keys and backup through your rollback window. After new writes reach the destination, reconcile them before switching back, or they will be lost.

## Known limitation

The integrity check of each value covers its type (version 3) and content, but not the property path or the item it belongs to. An encrypted value copied from one property or item to another property encrypted with the same key and encryption type still decrypts. Use separate client encryption keys for properties that must not be interchangeable, and validate decrypted values against your application's expectations.
