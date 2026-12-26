// One IndexedDB database per store of a Synqra stream: the database name carries the stream id and the store name (see
// IndexedDbBlobStorage.ComposeDatabaseName on the C# side). A different user re-logging into the same browser gets a
// different stream, hence different databases, and never sees the previous user's records. Connections are kept in a
// per-name map so a graceful re-login switch can open the new stream's databases while closing the old ones.
//
// The database's version is the store's upgrade flag: version N + 1 says upgrade N of its records is done (see
// IndexedDbBlobStorage). A database is opened at whatever version it has; raiseVersion moves it up, and every other tab's
// connection steps aside when it does.
const separator = "§";
// A store's unique tags (an event's EventId) live beside its records under "{storeName}#tag", so the store's own
// key range (and getKeys) never sees them.
const tagSuffix = "#tag";

interface OpenDb {
    readonly db: IDBDatabase;
    readonly objectStoreName: string;
}

const openDatabases = new Map<string, Promise<OpenDb>>();

// Tabs sharing a store tell each other of their appends: one BroadcastChannel per (database, store), named after both. A post
// reaches every other tab's channel of that name, never the channel it was posted on.
const peerChannelPrefix = "synqra-append:";
const peerChannels = new Map<string, BroadcastChannel>();

interface PeerAppendListener {
    invokeMethodAsync(method: string): Promise<void>;
}

function peerChannel(databaseName: string, storeName: string): BroadcastChannel | null {
    if (typeof BroadcastChannel === "undefined") {
        return null; // nothing to tell the other tabs with: each learns of the append from the master, as before
    }
    const name = `${peerChannelPrefix}${databaseName}:${storeName}`;
    let channel = peerChannels.get(name);
    if (!channel) {
        channel = new BroadcastChannel(name);
        peerChannels.set(name, channel);
    }
    return channel;
}

// From now on the listener (IndexedDbPeerAppendListener) is told of every append another tab makes to the store.
export function listenForPeerAppends(databaseName: string, storeName: string, listener: PeerAppendListener): void {
    const channel = peerChannel(databaseName, storeName);
    if (channel) {
        channel.onmessage = function () {
            listener.invokeMethodAsync("NotifyPeerAppended").catch(function (error: unknown) {
                console.error(`Synqra: another tab's append to ${storeName} was not told to this tab's storage.`, error);
            });
        };
    }
}

function getCompoundKey(storeName: string, keyText: string): string {
    return `${storeName}${separator}${keyText}`;
}

// Every compound key of one storeName: "{storeName}§" up to the highest character.
function storeRange(storeName: string): IDBKeyRange {
    const prefix = `${storeName}${separator}`;
    return IDBKeyRange.bound(prefix, `${prefix}\uffff`);
}

// Resolves when the transaction commits (not when a request is merely queued), rejects when it fails or aborts.
function completion(transaction: IDBTransaction): Promise<void> {
    return new Promise<void>((resolve, reject) => {
        transaction.oncomplete = () => resolve();
        transaction.onerror = () => reject(transaction.error);
        transaction.onabort = () => reject(transaction.error ?? new Error("IndexedDB transaction aborted"));
    });
}

// A read's result, handed over once its transaction has finished: whatever runs on a result handed over in the request's own
// callback runs while the transaction is still open, and every other tab's writer to the store waits for it.
async function finished<T>(transaction: IDBTransaction, read: Promise<T>): Promise<T> {
    const [result] = await Promise.all([read, completion(transaction)]);
    return result;
}

// Every page that opens a database holds a shared Web Lock named after it until the page goes away, so a page can tell whether
// any other page has the database open (isOpenElsewhere). The lock is never released here: the browser drops it with the page.
const openLockPrefix = "synqra-open:";
const openLocks = new Set<string>();

function holdOpenLock(databaseName: string): void {
    if (!openLocks.has(databaseName) && typeof navigator !== "undefined" && navigator.locks) {
        openLocks.add(databaseName);
        navigator.locks.request(`${openLockPrefix}${databaseName}`, { mode: "shared" }, () => new Promise<void>(() => { }));
    }
}

// Whether a page other than this one holds the database open now. A browser without Web Locks cannot tell: it answers true.
export async function isOpenElsewhere(databaseName: string): Promise<boolean> {
    let elsewhere = true;
    if (typeof navigator !== "undefined" && navigator.locks) {
        const state = await navigator.locks.query();
        const holders = (state.held ?? []).filter(x => x.name === `${openLockPrefix}${databaseName}`).length;
        elsewhere = holders > (openLocks.has(databaseName) ? 1 : 0);
    }
    return elsewhere;
}

export function initialize(databaseName: string, objectStoreName: string): Promise<OpenDb> {
    holdOpenLock(databaseName);
    let existing = openDatabases.get(databaseName);
    if (!existing) {
        existing = openCore(databaseName, objectStoreName);
        openDatabases.set(databaseName, existing);
    }
    return existing;
}

function openCore(databaseName: string, objectStoreName: string, version?: number): Promise<OpenDb> {
    const opening = new Promise<OpenDb>((resolve, reject) => {
        try {
            const request = version === undefined ? indexedDB.open(databaseName) : indexedDB.open(databaseName, version);

            request.onsuccess = function () {
                const db = request.result;
                // Another tab raises the version: this connection closes once its transactions end, and the next call reopens.
                db.onversionchange = function () {
                    db.close();
                    if (openDatabases.get(databaseName) === opening) {
                        openDatabases.delete(databaseName);
                    }
                };
                resolve({ db, objectStoreName });
            };

            request.onerror = function () {
                if (openDatabases.get(databaseName) === opening) {
                    openDatabases.delete(databaseName);
                }
                reject(request.error);
            };

            request.onblocked = function () {
                console.warn(`IndexedDB ${databaseName}: raising the version to ${version} waits for another tab to close its connection.`);
            };

            request.onupgradeneeded = function () {
                const db = request.result;
                if (!db.objectStoreNames.contains(objectStoreName)) {
                    db.createObjectStore(objectStoreName, { keyPath: "compoundKey" });
                }
            };
        } catch (error) {
            if (openDatabases.get(databaseName) === opening) {
                openDatabases.delete(databaseName);
            }
            reject(error);
        }
    });
    return opening;
}

// The database's version: 1 when new, N + 1 once upgrade N of its records is done.
export async function getVersion(databaseName: string, objectStoreName: string): Promise<number> {
    return (await initialize(databaseName, objectStoreName)).db.version;
}

// Moves the database up to the version, unless it is there already (another tab may have raised it first, even further).
// Returns the version it has afterwards.
export async function raiseVersion(databaseName: string, objectStoreName: string, version: number): Promise<number> {
    let opened = await initialize(databaseName, objectStoreName);
    if (opened.db.version < version) {
        opened.db.close();
        const raising = openCore(databaseName, objectStoreName, version);
        openDatabases.set(databaseName, raising);
        try {
            opened = await raising;
        } catch (error) {
            if (!(error instanceof DOMException) || error.name !== "VersionError") {
                throw error;
            }
            opened = await initialize(databaseName, objectStoreName); // raised past it meanwhile: opened as it is
        }
    }
    return opened.db.version;
}

// Deletes a whole database: "absent" when there is none, "deleted", or "blocked" while another tab holds it open (the
// deletion then completes by itself when that tab closes).
export async function deleteDatabase(databaseName: string): Promise<string> {
    let outcome = "absent";
    if ((await indexedDB.databases()).some(x => x.name === databaseName)) {
        await closeDatabase(databaseName);
        outcome = await new Promise<string>((resolve, reject) => {
            const request = indexedDB.deleteDatabase(databaseName);
            request.onsuccess = () => resolve("deleted");
            request.onerror = () => reject(request.error);
            request.onblocked = () => resolve("blocked");
        });
    }
    return outcome;
}

// Gracefully stop using a stream's database — closes the connection and drops it from the map so
// the next initialize() reopens it fresh. Used on re-login to release the previous stream before
// switching to the next one.
export async function closeDatabase(databaseName: string): Promise<void> {
    const existing = openDatabases.get(databaseName);
    if (!existing) {
        return;
    }

    openDatabases.delete(databaseName);
    for (const [name, channel] of peerChannels) {
        if (name.startsWith(`${peerChannelPrefix}${databaseName}:`)) {
            channel.close();
            peerChannels.delete(name);
        }
    }
    try {
        const opened = await existing;
        opened.db.close();
    } catch {
        // A database that never finished opening has nothing to close.
    }
}

export async function addBlob(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    keyText: string,
    blob: Uint8Array | number[],
    json?: string | null
): Promise<void> {
    const opened = await initialize(databaseName, objectStoreName);
    const transaction = opened.db.transaction(opened.objectStoreName, "readwrite");
    const collection = transaction.objectStore(opened.objectStoreName);

    collection.add({
        compoundKey: getCompoundKey(storeName, keyText),
        storeName,
        keyText,
        bin: blob,
        // Optional human-readable mirror of the same record, alongside `bin` — not a
        // separate store/key. Only present when the caller asked for it (see
        // IJsonMirrorBlobStorage/IndexedDbBlobStorageOptions.PopulateDebugJson).
        json: json ?? undefined
    });
    await completion(transaction); // a failed write (a duplicate key) surfaces instead of vanishing
}

// The keys of one partition of a store (those whose key text starts with partitionText), or of the whole store.
function tailRange(storeName: string, partitionText: string | null | undefined): IDBKeyRange {
    const prefix = `${storeName}${separator}${partitionText ?? ""}`;
    return IDBKeyRange.bound(prefix, `${prefix}\uffff`);
}

// The last key of the partition (of the store when partitionText is null), or null when it holds none.
export async function getTailKey(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    partitionText?: string | null
): Promise<string | null> {
    const opened = await initialize(databaseName, objectStoreName);

    const transaction = opened.db.transaction(opened.objectStoreName, "readonly");
    return await finished(transaction, new Promise<string | null>((resolve, reject) => {
        const request = transaction.objectStore(opened.objectStoreName).openKeyCursor(tailRange(storeName, partitionText), "prev");
        request.onsuccess = function () {
            const cursor = request.result;
            resolve(cursor ? String(cursor.primaryKey).substring(storeName.length + separator.length) : null);
        };
        request.onerror = function () {
            reject(request.error);
        };
    }));
}

// One readwrite transaction: IndexedDB runs readwrite transactions on a store one at a time, across tabs too, so
// the check and the write cannot interleave with another writer's. Returns "appended", "duplicate" (the tag is
// stored already) or "tailMoved" (the last key of the partition is not expectedTail; null = empty), writing only on "appended".
export async function appendAtTail(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    keyText: string,
    blob: Uint8Array | number[],
    json: string | null | undefined,
    uniqueTag: string,
    expectedTail: string | null | undefined,
    partitionText?: string | null
): Promise<string> {
    const opened = await initialize(databaseName, objectStoreName);
    const transaction = opened.db.transaction(opened.objectStoreName, "readwrite");
    const collection = transaction.objectStore(opened.objectStoreName);
    const tagStoreName = `${storeName}${tagSuffix}`;
    const tagKey = getCompoundKey(tagStoreName, uniqueTag);
    let outcome = "appended";

    const tagRequest = collection.getKey(tagKey);
    tagRequest.onsuccess = function () {
        if (tagRequest.result !== undefined) {
            outcome = "duplicate";
        } else {
            const tailRequest = collection.openKeyCursor(tailRange(storeName, partitionText), "prev");
            tailRequest.onsuccess = function () {
                const cursor = tailRequest.result;
                const tail = cursor ? String(cursor.primaryKey).substring(storeName.length + separator.length) : null;
                if (tail !== (expectedTail ?? null)) {
                    outcome = "tailMoved";
                } else {
                    collection.add({ compoundKey: getCompoundKey(storeName, keyText), storeName, keyText, bin: blob, json: json ?? undefined });
                    collection.add({ compoundKey: tagKey, storeName: tagStoreName, keyText: uniqueTag, bin: new Uint8Array(0), json: keyText });
                }
            };
        }
    };

    await completion(transaction);
    if (outcome === "appended") {
        peerChannel(databaseName, storeName)?.postMessage(keyText); // committed: the other tabs find it in the store
    }
    return outcome;
}

// appendAtTail for a run of records in one readwrite transaction: the tail is checked once, each record's tag on its own.
// Keys ascend and all lie in one partition, after expectedTail. Returns "tailMoved" (nothing written) or one outcome per
// record, "appended" or "duplicate" (its tag is stored already; it is left out). One transaction for a backlog of a
// thousand events, where one each held a replay to about 140 events a second (WI 525).
export async function appendBatchAtTail(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    keyTexts: string[],
    blobs: (Uint8Array | number[])[],
    jsons: (string | null)[],
    uniqueTags: string[],
    expectedTail: string | null | undefined,
    partitionText?: string | null
): Promise<string[]> {
    const opened = await initialize(databaseName, objectStoreName);
    const transaction = opened.db.transaction(opened.objectStoreName, "readwrite");
    const collection = transaction.objectStore(opened.objectStoreName);
    const tagStoreName = `${storeName}${tagSuffix}`;
    const outcomes: string[] = keyTexts.map(() => "appended");
    let tailMoved = false;

    const tailRequest = collection.openKeyCursor(tailRange(storeName, partitionText), "prev");
    tailRequest.onsuccess = function () {
        const cursor = tailRequest.result;
        const tail = cursor ? String(cursor.primaryKey).substring(storeName.length + separator.length) : null;
        if (tail !== (expectedTail ?? null)) {
            tailMoved = true;
        } else {
            keyTexts.forEach((keyText, i) => {
                const tagKey = getCompoundKey(tagStoreName, uniqueTags[i]);
                const tagRequest = collection.getKey(tagKey);
                tagRequest.onsuccess = function () {
                    if (tagRequest.result !== undefined) {
                        outcomes[i] = "duplicate";
                    } else {
                        collection.add({ compoundKey: getCompoundKey(storeName, keyText), storeName, keyText, bin: blobs[i], json: jsons[i] ?? undefined });
                        collection.add({ compoundKey: tagKey, storeName: tagStoreName, keyText: uniqueTags[i], bin: new Uint8Array(0), json: keyText });
                    }
                };
            });
        }
    };

    await completion(transaction);
    const appended = !tailMoved && outcomes.some(x => x === "appended");
    if (appended) {
        peerChannel(databaseName, storeName)?.postMessage(keyTexts[keyTexts.length - 1]); // committed: the other tabs find them in the store
    }
    return tailMoved ? ["tailMoved"] : outcomes;
}

export async function getBlob(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    keyText: string
): Promise<Uint8Array | number[] | null> {
    const opened = await initialize(databaseName, objectStoreName);

    const transaction = opened.db.transaction(opened.objectStoreName, "readonly");
    return await finished(transaction, new Promise<Uint8Array | number[] | null>((resolve, reject) => {
        const collection = transaction.objectStore(opened.objectStoreName);
        const request = collection.get(getCompoundKey(storeName, keyText));

        request.onsuccess = function () {
            const result = request.result as { bin?: Uint8Array | number[] | null; Bin?: Uint8Array | number[] | null } | undefined;
            if (!result) {
                resolve(null);
                return;
            }

            resolve(result.bin ?? result.Bin ?? null);
        };

        request.onerror = function () {
            reject(request.error);
        };
    }));
}

export async function getKeys(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    fromKeyText?: string | null,
    fromExclusive = false,
    pageSize = 1024
): Promise<string[]> {
    const opened = await initialize(databaseName, objectStoreName);

    const transaction = opened.db.transaction(opened.objectStoreName, "readonly");
    return await finished(transaction, new Promise<string[]>((resolve, reject) => {
        const collection = transaction.objectStore(opened.objectStoreName);
        const prefix = `${storeName}${separator}`;
        const startKey = fromKeyText !== undefined && fromKeyText !== null
            ? getCompoundKey(storeName, fromKeyText)
            : prefix;
        const request = collection.openKeyCursor(IDBKeyRange.lowerBound(startKey, !!fromExclusive && fromKeyText !== undefined && fromKeyText !== null));
        const keys: string[] = [];

        request.onsuccess = function (event) {
            const cursor = (event.target as IDBRequest<IDBCursorWithValue | IDBCursor | null>).result;
            if (!cursor) {
                resolve(keys);
                return;
            }

            const compoundKey = String(cursor.primaryKey);
            if (!compoundKey.startsWith(prefix)) {
                resolve(keys);
                return;
            }

            keys.push(compoundKey.substring(prefix.length));
            if (keys.length >= pageSize) {
                resolve(keys);
                return;
            }

            cursor.continue();
        };

        request.onerror = function () {
            reject(request.error);
        };
    }));
}

// One page of records in one readonly transaction, packed into a single buffer so the whole page crosses to .NET as one
// byte array: per record a 4-byte little-endian key length, the key's UTF-8, a 4-byte blob length, the blob. Reading
// a log with getKeys + one getBlob per key costs a transaction per record (minutes for a 14k-event browser log).
export async function getBlobsPage(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    fromKeyText?: string | null,
    fromExclusive = false,
    pageSize = 1024
): Promise<Uint8Array> {
    const opened = await initialize(databaseName, objectStoreName);

    const transaction = opened.db.transaction(opened.objectStoreName, "readonly");
    return await finished(transaction, new Promise<Uint8Array>((resolve, reject) => {
        const collection = transaction.objectStore(opened.objectStoreName);
        const prefix = `${storeName}${separator}`;
        const hasFrom = fromKeyText !== undefined && fromKeyText !== null;
        const startKey = hasFrom ? getCompoundKey(storeName, fromKeyText as string) : prefix;
        const request = collection.openCursor(IDBKeyRange.lowerBound(startKey, !!fromExclusive && hasFrom));
        const encoder = new TextEncoder();
        const parts: { key: Uint8Array; blob: Uint8Array }[] = [];
        let total = 0;

        const finish = () => {
            const packed = new Uint8Array(total);
            const view = new DataView(packed.buffer);
            let at = 0;
            for (const part of parts) {
                view.setUint32(at, part.key.length, true);
                packed.set(part.key, at + 4);
                at += 4 + part.key.length;
                view.setUint32(at, part.blob.length, true);
                packed.set(part.blob, at + 4);
                at += 4 + part.blob.length;
            }
            resolve(packed);
        };

        request.onsuccess = function (event) {
            const cursor = (event.target as IDBRequest<IDBCursorWithValue | null>).result;
            if (!cursor) {
                finish();
                return;
            }

            const compoundKey = String(cursor.primaryKey);
            if (!compoundKey.startsWith(prefix)) {
                finish();
                return;
            }

            const value = cursor.value;
            const bin = value ? (value.bin ?? value.Bin ?? null) : null;
            const blob = bin instanceof Uint8Array ? bin : bin ? new Uint8Array(bin) : new Uint8Array(0);
            const key = encoder.encode(compoundKey.substring(prefix.length));
            parts.push({ key, blob });
            total += 8 + key.length + blob.length;
            if (parts.length >= pageSize) {
                finish();
                return;
            }

            cursor.continue();
        };
        request.onerror = function () {
            reject(request.error);
        };
    }));
}

// One readonly transaction, one request (getAllKeys): up to pageSize key texts of the store after the key, no values read.
export async function getKeyPage(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    fromKeyText?: string | null,
    fromExclusive = false,
    pageSize = 4096
): Promise<string[]> {
    const opened = await initialize(databaseName, objectStoreName);

    const transaction = opened.db.transaction(opened.objectStoreName, "readonly");
    return await finished(transaction, new Promise<string[]>((resolve, reject) => {
        const collection = transaction.objectStore(opened.objectStoreName);
        const prefix = `${storeName}${separator}`;
        const hasFrom = fromKeyText !== undefined && fromKeyText !== null;
        const startKey = hasFrom ? getCompoundKey(storeName, fromKeyText as string) : prefix;
        const request = collection.getAllKeys(IDBKeyRange.bound(startKey, `${prefix}￿`, !!fromExclusive && hasFrom), pageSize);

        request.onsuccess = function () {
            resolve((request.result as IDBValidKey[]).map(key => String(key).substring(prefix.length)));
        };

        request.onerror = function () {
            reject(request.error);
        };
    }));
}

export async function deleteByKey(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    keyText: string
): Promise<void> {
    const opened = await initialize(databaseName, objectStoreName);
    const transaction = opened.db.transaction(opened.objectStoreName, "readwrite");
    const collection = transaction.objectStore(opened.objectStoreName);
    collection.delete(getCompoundKey(storeName, keyText));
    await completion(transaction);
}

// Used by resync recovery — wipes every record for this storeName only, not the whole
// database (one per-stream database can hold records for more than one storeName, see
// getCompoundKey), by deleting this storeName's key range and its tags.
export async function clearStore(
    databaseName: string,
    objectStoreName: string,
    storeName: string
): Promise<void> {
    const opened = await initialize(databaseName, objectStoreName);
    const transaction = opened.db.transaction(opened.objectStoreName, "readwrite");
    const collection = transaction.objectStore(opened.objectStoreName);
    collection.delete(storeRange(storeName));
    collection.delete(storeRange(`${storeName}${tagSuffix}`)); // its tags too, or a resync could not append the same events again
    await completion(transaction);
}
