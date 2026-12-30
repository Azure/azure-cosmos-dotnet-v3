# Adopt authenticated type markers

`EncryptionFormatVersion.MdeAuthenticatedTypeMarker` (4) makes the integrity check of each encrypted value also cover the value's type. It is opt-in:

- **Writing** format 4: set `EncryptionOptions.UseAuthenticatedTypeMarkers = true` on the `EncryptionItemRequestOptions` used for create, replace, and upsert (containers configured with `RequireAuthenticatedTypeMarkers()` always write format 4). Requires `CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized`.
- **Reading**: all supported versions read both format 3 and format 4 documents by default. `container.RequireAuthenticatedTypeMarkers()` returns a new encryption container that rejects format 3 documents and documents written with the legacy `AEAes256CbcHmacSha256Randomized` algorithm. The original container is not changed.

The format version is stored per document, so a container can hold a mix of both formats while you migrate.

## Requirements

Deploy a version of `Microsoft.Azure.Cosmos.Encryption.Custom` that understands format 4 to **every** reader before any writer enables `UseAuthenticatedTypeMarkers`. Older readers reject format 4 documents with an unknown-format error.

## 1. Write new data in format 4

After all readers are updated, set `UseAuthenticatedTypeMarkers = true` in every writer's `EncryptionOptions`. New and updated documents are written in format 4.

## 2. Re-encrypt existing documents

Rewrite each existing format 3 document through the SDK so it is encrypted again in format 4. Do not copy raw encrypted JSON.

Before rewriting, reconcile sensitive values with an independently trusted record (for example, the system of record or a verified export). Check each value's type as well as its content; if you cannot establish the intended value and type, stop and resolve the item instead of making an uncertain interpretation permanent. Do not log plaintext items.

`ToVerifiedOrder` below is an **application-provided** step that validates the decrypted item and returns the application object to write back.

```csharp
// container = database.GetContainer("orders").WithEncryptor(encryptor);
EncryptionItemRequestOptions writeOptions = new EncryptionItemRequestOptions
{
    EncryptionOptions = new EncryptionOptions
    {
        DataEncryptionKeyId = "orders-key",
        EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
        PathsToEncrypt = new[] { "/customerEmail" },
        UseAuthenticatedTypeMarkers = true,
    },
};

using FeedIterator<DecryptableItem> iterator = container.GetItemQueryIterator<DecryptableItem>(
    "SELECT * FROM c WHERE c._ei._ef = 3");

while (iterator.HasMoreResults)
{
    foreach (DecryptableItem item in await iterator.ReadNextAsync())
    {
        (JObject document, _) = await item.GetItemAsync<JObject>();
        Order order = await ToVerifiedOrder(document);

        writeOptions.IfMatchEtag = document.Value<string>("_etag");
        await container.ReplaceItemAsync(order, order.Id, new PartitionKey(order.TenantId), writeOptions);
    }
}
```

Using `IfMatchEtag` prevents overwriting a document that a concurrent writer changed after it was read; re-read and re-validate on a precondition failure. Keep `PathsToEncrypt` and the key identical to your existing configuration so no field is written in plaintext.

## 3. Require format 4 on read

When the query `SELECT VALUE COUNT(1) FROM c WHERE c._ei._ef = 3` returns 0 and all writers use `UseAuthenticatedTypeMarkers`, enable the read-side check on every reader:

```csharp
Container container = database.GetContainer("orders")
    .WithEncryptor(encryptor)
    .RequireAuthenticatedTypeMarkers();
```

Reads of format 3 documents then fail (wrapped in an `EncryptionException` when read through `DecryptableItem`). Writes through this container always use format 4, and writes with the legacy algorithm fail. Keep the previous configuration available through your rollback window.

**Every reader must use this setting.** The format version is stored in document metadata that the integrity check does not cover. A reader that still accepts format 3 can be given a format 4 document relabelled as format 3, which then decodes to an altered value instead of failing.

### Require specific properties to be encrypted

`RequireAuthenticatedTypeMarkers()` validates the properties that a document lists as encrypted. That list is also stored in document metadata, so on its own it does not detect a property whose encrypted value was replaced by plaintext and removed from the list. To fail those reads, pass the top-level paths that must always be encrypted:

```csharp
Container container = database.GetContainer("orders")
    .WithEncryptor(encryptor)
    .RequireAuthenticatedTypeMarkers(new[] { "/customerEmail" });
```

A read then fails when any of these properties is present with a non-null value but is not listed as encrypted, including when the document has no encryption metadata. Absent or `null` properties are accepted. Alternatively, check `DecryptionContext.DecryptionInfoList[*].PathsDecrypted` after each read.

## What format 3 does not protect

Until all documents are rewritten and every reader requires format 4, the following remain possible for format 3 documents:

- Exchanging one scalar type for another of the same encoded size, for example a number stored as an integer read back as a floating-point value. Values whose decrypted size does not match their type, and values marked as arrays or objects that do not decode to exactly one JSON array or object, are rejected.
- Relabelling a format 4 document as format 3, as described above.

## Known limitation

The integrity check of each value covers its type (format 4) and content, but not the property name or document it belongs to. An encrypted value copied from one property or document to another property encrypted with the same key still decrypts. Use separate data encryption keys for properties that must not be interchangeable, and validate decrypted values against your application's expectations.
