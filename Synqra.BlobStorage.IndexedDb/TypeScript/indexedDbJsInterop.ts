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

// Every page that uses a database holds the Web Lock "synqra-open:{database}", shared, and every write waits for it: one page clears
// the database only while it holds that lock exclusively (acquireAlone), so no other page's write lands inside the clear. The
// browser drops a page's locks when the page goes away, so a page that dies holding it alone blocks nobody.
const openLockPrefix = "synqra-open:";
// How long a page counts as in use after the person's last input there: it then keeps the database (answers busy).
const inUseMilliseconds = 10_000;
// The database's reset count: bumped in the transaction of every clear, kept outside each store's key range so no clear takes it.
const epochKey = "#synqra-epoch";
const staleMessage = "Synqra: another page cleared this local log; this page's copy is gone and it writes nothing more. Reload the page.";

interface YieldListener {
    invokeMethodAsync<T>(method: string, ...args: unknown[]): Promise<T>;
}

interface Hold {
    readonly databaseName: string;
    objectStoreName: string;
    ready: Promise<void>; // resolves once this page holds the lock, shared or alone
    sharing: AbortController | null; // this page's newest request for the lock, shared: aborted by letting go, granted or not
    release: (() => void) | null; // lets go of the hold this page has now
    turn: number; // counts the times this page let go: what began before the last one no longer speaks for this page
    epoch: number | null; // the reset count this page's copy belongs to, once read
    stale: boolean; // another page cleared the database since this page's copy: every write is refused
    asking: AbortController | null; // this page's request for the lock alone, until it is granted or given up
    alone: { readonly id: string; cleared: boolean } | null; // this page's own clear, while it holds the lock alone
    closed: boolean; // the page stopped using the database: a hold granted late is let go at once
    yielding: boolean; // let go for another page's clear, until it has the lock again
    owesAnswer: boolean; // its storage let go, and has not heard yet whether the database was cleared
    answering: Promise<boolean> | null; // the answer to a request to let go, while it is worked out: true, busy
    away: boolean; // let go on freeze or pagehide, until resume or pageshow
    writes: number; // writes under way: a page writing is in use
    backAgain: ((ready: Promise<void>) => void) | null; // hands the writes waiting while away the hold asked for on coming back
    listener: YieldListener | null;
    channel: BroadcastChannel | null;
}

const holds = new Map<string, Hold>();
let lastInput = 0;
let lifecycleWatched = false;

function hasLocks(): boolean {
    return typeof navigator !== "undefined" && !!navigator.locks;
}

// The page's hold of the database's lock, taken the first time the database is used.
function hold(databaseName: string, objectStoreName: string): Hold {
    let existing = holds.get(databaseName);
    if (!existing) {
        existing = { databaseName, objectStoreName, ready: Promise.resolve(), sharing: null, release: null, turn: 0, epoch: null, stale: false, asking: null, alone: null, closed: false, yielding: false, owesAnswer: false, answering: null, away: false, writes: 0, backAgain: null, listener: null, channel: null };
        holds.set(databaseName, existing);
        watchLifecycle();
        takeShared(existing);
        if (typeof BroadcastChannel !== "undefined") {
            const channel = new BroadcastChannel(`${openLockPrefix}${databaseName}`);
            channel.onmessage = event => answerRelease(existing!, event.data);
            existing.channel = channel;
        }
    }
    return existing;
}

// Asks for the lock, shared; writes wait until it is granted. Resolves true once held, false when this page let go first: a request
// still waiting then is dropped, or it would be granted to a page that is frozen, or on top of a later one. Without Web Locks, or
// where the browser refuses them, every write goes ahead, as before.
function takeShared(state: Hold): Promise<boolean> {
    letGo(state);
    let held = Promise.resolve(true);
    if (hasLocks()) {
        const request = new AbortController();
        state.sharing = request;
        held = new Promise<boolean>(resolve => {
            navigator.locks.request(`${openLockPrefix}${state.databaseName}`, { mode: "shared", signal: request.signal }, () => {
                resolve(!request.signal.aborted);
                return request.signal.aborted ? undefined : new Promise<void>(done => { state.release = done; });
            }).catch((error: unknown) => {
                if (!request.signal.aborted) {
                    console.error(`Synqra: the browser refused the lock of ${state.databaseName}; this page writes without it.`, error);
                }
                resolve(!request.signal.aborted);
            });
        });
    }
    state.ready = held.then(() => undefined);
    return held;
}

function letGo(state: Hold): void {
    state.turn++;
    state.sharing?.abort();
    state.sharing = null;
    state.release?.();
    state.release = null;
}

// Resolves once this page holds the lock; let go while this waited, it waits for the next hold too.
async function whenHeld(state: Hold): Promise<void> {
    let ready: Promise<void>;
    do {
        ready = state.ready;
        await ready;
    } while (ready !== state.ready);
}

// A write waits for the lock, and is refused once another page cleared the database under this page's copy.
async function writable(state: Hold): Promise<void> {
    await whenHeld(state);
    while (state.away || state.yielding && !state.stale) {
        await whenHeld(state); // let go in the step between
    }
    if (state.stale) {
        throw new Error(staleMessage);
    }
    state.writes++; // in one step with the check, so no letting go comes between; tracked counts it down
}

async function tracked<T>(databaseName: string, objectStoreName: string, write: () => Promise<T>): Promise<T> {
    const state = hold(databaseName, objectStoreName);
    await writable(state);
    try {
        return await write();
    } catch (error) {
        throw state.stale ? new Error(`${staleMessage} (${error})`, { cause: error }) : error;
    } finally {
        state.writes--;
    }
}

// Runs a write's requests only while the database is still the one this page's copy belongs to: the reset count is read in the write's
// own transaction, so a clear by any page, one that asked nobody included, is seen before a record lands after it.
function ifNotCleared(databaseName: string, transaction: IDBTransaction, collection: IDBObjectStore, write: () => void): void {
    const request = collection.get(epochKey);
    request.onsuccess = function () {
        const state = holds.get(databaseName);
        const now = request.result?.json ? Number(request.result.json) : 0;
        if (state && state.epoch !== null && now !== state.epoch) {
            markCleared(state);
            transaction.abort();
        } else {
            write();
        }
    };
}

// Another page cleared the database under this page's copy: it writes nothing more, and its storage hears so, once.
function markCleared(state: Hold): void {
    if (!state.stale) {
        state.stale = true;
        tellBack(state, true);
    }
}

// Deletes the store's records and tags and moves the reset count, in one transaction; this page goes on with the emptied store.
async function wipe(state: Hold, storeName: string): Promise<void> {
    const opened = await initialize(state.databaseName, state.objectStoreName);
    const transaction = opened.db.transaction(opened.objectStoreName, "readwrite");
    const collection = transaction.objectStore(opened.objectStoreName);
    ifNotCleared(state.databaseName, transaction, collection, () => {
        collection.delete(storeRange(storeName));
        collection.delete(storeRange(`${storeName}${tagSuffix}`)); // its tags too, or a resync could not append the same events again
        const request = collection.get(epochKey);
        request.onsuccess = function () {
            const epoch = (request.result?.json ? Number(request.result.json) : 0) + 1;
            collection.put({ compoundKey: epochKey, storeName: epochKey, keyText: "", bin: new Uint8Array(0), json: String(epoch) });
            transaction.addEventListener("complete", () => { state.epoch = epoch; }); // before any later transaction of this page runs
        };
    });
    await completion(transaction);
}

async function readEpoch(databaseName: string, objectStoreName: string): Promise<number> {
    let opening = openDatabases.get(databaseName);
    if (!opening) { // the caller holds the lock: not behind the gate, which may be waiting for this very answer
        opening = openCore(databaseName, objectStoreName);
        openDatabases.set(databaseName, opening);
    }
    const opened = await opening;
    const transaction = opened.db.transaction(opened.objectStoreName, "readonly");
    const record = await finished(transaction, new Promise<{ json?: string } | undefined>((resolve, reject) => {
        const request = transaction.objectStore(opened.objectStoreName).get(epochKey);
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    }));
    return record?.json ? Number(record.json) : 0;
}

// Asks for the lock again after letting go, and compares the reset count: moved, the database was cleared meanwhile, and this page
// refuses every write from then on. The writes that waited go on only after the comparison. A count that cannot be read counts as
// moved: a page that cannot tell must not write. Then the page's storage hears whether it was reset, if it let go or must know.
function comeBack(state: Hold): void {
    const held = takeShared(state);
    const turn = state.turn;
    const back = held.then(async () => {
        if (turn === state.turn) { // else it let go again first: the next time back does all this
            try {
                const now = await readEpoch(state.databaseName, state.objectStoreName);
                state.stale = state.stale || (state.epoch !== null && now !== state.epoch);
                state.epoch = now;
            } catch (error) {
                console.error(`Synqra: this page could not tell whether ${state.databaseName} was cleared while it let go; it writes nothing more.`, error);
                state.stale = true;
            }
        }
        if (turn === state.turn) {
            state.yielding = false;
            if (!state.closed && (state.stale || state.owesAnswer)) {
                state.owesAnswer = false;
                tellBack(state, state.stale);
            }
        }
    });
    state.ready = back;
    state.backAgain?.(back);
    state.backAgain = null;
}

function tellBack(state: Hold, reset: boolean): void {
    state.listener?.invokeMethodAsync("CompleteYield", reset).catch(function (error: unknown) {
        console.error(`Synqra: whether ${state.databaseName} was cleared while this page let go was not told to its storage.`, error);
    });
}

// Another page asks every holder to let go so it can clear the database, or tells it cleared it without asking. A busy page says so;
// letting go needs no answer, the lock tells it. Two pages asking at once get one answer: the page is asked once.
async function answerRelease(state: Hold, message: { kind?: string; id?: string; epoch?: number }): Promise<void> {
    if (message?.kind === "cleared") {
        if (!state.yielding && !state.away && state.epoch !== null && message.epoch !== undefined && message.epoch > state.epoch) {
            markCleared(state); // letting go or away, it compares the count on coming back
        }
    } else if (message?.kind === "release-requested" && message.id) {
        state.answering ??= decideBusy(state).finally(() => { state.answering = null; });
        if (await state.answering) {
            state.channel?.postMessage({ kind: "busy", id: message.id });
        }
    }
}

// A page in use keeps the database: one the person is looking at that had input lately, one with writes under way, one whose storage
// declines, one clearing it itself (two that ask at once both get busy, and neither clears). Any other lets go, then asks for the
// lock again: the request queues behind the clearing page's, so this page has it again once that page is done.
async function decideBusy(state: Hold): Promise<boolean> {
    let busy = false;
    if (state.alone || state.asking) {
        busy = true;
    } else if (!state.yielding && !state.away) {
        const visible = typeof document !== "undefined" && !document.hidden;
        busy = state.writes > 0 || (visible && Date.now() - lastInput < inUseMilliseconds);
        if (!busy) {
            try {
                state.epoch ??= await readEpoch(state.databaseName, state.objectStoreName); // what its copy is compared with on coming back: read before the storage lets go
                busy = state.listener ? await state.listener.invokeMethodAsync<boolean>("RequestYield") : false;
                state.owesAnswer = !busy;
            } catch (error) {
                console.error(`Synqra: this page's storage did not answer another page's request to clear ${state.databaseName}; it keeps it.`, error);
                busy = true;
            }
        }
        if (!busy && !state.away) { // frozen meanwhile, it let go already and compares on coming back
            if (state.writes > 0 || state.alone || state.asking) { // a write may have started while the storage answered
                busy = true;
                state.owesAnswer = false;
                tellBack(state, false); // its storage let go, and has the database still
            } else {
                state.yielding = true; // from here to comeBack nothing else runs: a write after it waits for the hold asked for again
                comeBack(state);
            }
        }
    }
    return busy;
}

// From now on the storage (IndexedDbSharedListener) answers other pages' requests to clear the database, and hears the outcome.
export function listenForYieldRequests(databaseName: string, objectStoreName: string, listener: YieldListener): void {
    hold(databaseName, objectStoreName).listener = listener;
}

// After a request for the lock alone was given up. A page that went away meanwhile asks, or asked, on coming back instead.
function retakeShared(state: Hold, turn: number): Promise<void> {
    state.asking = null;
    if (turn === state.turn) {
        takeShared(state);
    }
    return state.ready;
}

// Holds the lock alone: lets go of this page's shared hold, queues for the lock exclusively, and only then asks the others to let
// go, so their next requests queue behind it. Gives up once one answers busy, or after waitMilliseconds. Returns the handle of the
// hold, or null when given up (this page holds it shared again). Without Web Locks or BroadcastChannel nobody can be asked: null.
export async function acquireAlone(databaseName: string, objectStoreName: string, waitMilliseconds: number): Promise<string | null> {
    const state = hold(databaseName, objectStoreName);
    await whenHeld(state);
    let handle: string | null = null;
    if (hasLocks() && state.channel && !state.stale && !state.alone && !state.asking && !state.yielding && !state.away) {
        const id = `${Date.now()}-${Math.random()}`;
        const controller = new AbortController();
        state.asking = controller;
        letGo(state);
        const turn = state.turn;
        const granted = new Promise<boolean>((resolve, reject) => {
            navigator.locks.request(`${openLockPrefix}${databaseName}`, { mode: "exclusive", signal: controller.signal }, () => {
                state.asking = null;
                state.alone = { id, cleared: false };
                resolve(true);
                return new Promise<void>(done => { state.release = done; });
            }).catch((error: unknown) => {
                if (error instanceof DOMException && error.name === "AbortError") {
                    resolve(false);
                } else {
                    reject(error);
                }
            });
        });
        state.ready = granted.then(ok => {
            if (!ok) {
                return retakeShared(state, turn); // given up: this page's own writes wait until it holds it shared again
            }
        }, () => retakeShared(state, turn));
        const listen = new BroadcastChannel(`${openLockPrefix}${databaseName}`); // a page hears its own channel's posts on another instance only
        listen.onmessage = event => {
            if (event.data?.kind === "busy" && event.data.id === id) {
                controller.abort();
            }
        };
        const timer = setTimeout(() => controller.abort(), waitMilliseconds);
        state.channel.postMessage({ kind: "release-requested", id });
        try {
            if (await granted) {
                handle = id;
            }
        } finally {
            clearTimeout(timer);
            listen.close();
        }
    }
    return handle;
}

// The clear, while this page holds the lock alone: the store's records and tags go, and the reset count moves in the same
// transaction. False when this page no longer holds it alone (it gave it up on freeze): nothing was cleared.
export async function clearAlone(databaseName: string, objectStoreName: string, storeName: string, handle: string): Promise<boolean> {
    const state = hold(databaseName, objectStoreName);
    let cleared = false;
    if (state.alone?.id === handle) {
        await wipe(state, storeName);
        if (state.alone) {
            state.alone.cleared = true;
        }
        cleared = true;
    }
    return cleared;
}

// Ends this page's hold alone; it holds the lock shared again, after the pages that queued meanwhile.
export function releaseAlone(databaseName: string, handle: string): void {
    const state = holds.get(databaseName);
    if (state?.alone?.id === handle) {
        state.alone = null;
        letGo(state);
        takeShared(state);
    }
}

// A frozen page cannot answer, so it lets go on freeze (and on pagehide) and asks again on resume (and pageshow), learning there
// whether it was cleared meanwhile. A page frozen during its own clear gives it up; once it had cleared, its copy is the old log's.
function watchLifecycle(): void {
    if (!lifecycleWatched && typeof document !== "undefined") {
        lifecycleWatched = true;
        const away = () => {
            for (const state of holds.values()) {
                if (!state.away) {
                    state.away = true;
                    if (state.alone) {
                        state.stale = state.stale || state.alone.cleared;
                        state.alone = null;
                    }
                    state.asking?.abort(); // granted to a frozen page, it would hold every other one up
                    letGo(state);
                    state.ready = new Promise<void>(resolve => { state.backAgain = resolve; }); // writes wait until back
                }
            }
        };
        const back = () => {
            for (const state of holds.values()) {
                if (state.away) {
                    state.away = false;
                    comeBack(state);
                }
            }
        };
        document.addEventListener("freeze", away);
        document.addEventListener("resume", back);
        window.addEventListener("pagehide", event => { if (event.persisted) { away(); } });
        window.addEventListener("pageshow", event => { if (event.persisted) { back(); } });
        for (const kind of ["keydown", "pointerdown", "input", "wheel", "touchstart"]) {
            document.addEventListener(kind, () => { lastInput = Date.now(); }, { capture: true, passive: true });
        }
    }
}

export function initialize(databaseName: string, objectStoreName: string): Promise<OpenDb> {
    let existing = openDatabases.get(databaseName);
    if (!existing) {
        const state = hold(databaseName, objectStoreName);
        existing = openCore(databaseName, objectStoreName, undefined, whenHeld(state)); // not while another page clears it
        openDatabases.set(databaseName, existing);
        if (state.epoch === null) {
            existing.then(() => readEpoch(databaseName, objectStoreName)).then(epoch => { state.epoch ??= epoch; }, (error: unknown) => {
                console.error(`Synqra: the reset count of ${databaseName} was not read; it is read again before this page lets go.`, error);
            });
        }
    }
    return existing;
}

function openCore(databaseName: string, objectStoreName: string, version?: number, gate?: Promise<void>): Promise<OpenDb> {
    const opening = new Promise<OpenDb>((resolve, reject) => (gate ?? Promise.resolve()).then(() => {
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
    }));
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
    const state = holds.get(databaseName);
    if (state) { // or this page would go on answering for a database it no longer uses
        holds.delete(databaseName);
        state.closed = true;
        state.asking?.abort();
        letGo(state);
        state.channel?.close();
    }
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

async function addBlobUnguarded(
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

    ifNotCleared(databaseName, transaction, collection, () => collection.add({
        compoundKey: getCompoundKey(storeName, keyText),
        storeName,
        keyText,
        bin: blob,
        // Optional human-readable mirror of the same record, alongside `bin` — not a
        // separate store/key. Only present when the caller asked for it (see
        // IJsonMirrorBlobStorage/IndexedDbBlobStorageOptions.PopulateDebugJson).
        json: json ?? undefined
    }));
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
async function appendAtTailUnguarded(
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

    ifNotCleared(databaseName, transaction, collection, () => {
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
    });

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
async function appendBatchAtTailUnguarded(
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

    ifNotCleared(databaseName, transaction, collection, () => {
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
    });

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

async function deleteByKeyUnguarded(
    databaseName: string,
    objectStoreName: string,
    storeName: string,
    keyText: string
): Promise<void> {
    const opened = await initialize(databaseName, objectStoreName);
    const transaction = opened.db.transaction(opened.objectStoreName, "readwrite");
    const collection = transaction.objectStore(opened.objectStoreName);
    ifNotCleared(databaseName, transaction, collection, () => collection.delete(getCompoundKey(storeName, keyText)));
    await completion(transaction);
}

// Every write waits for this page's hold of the lock and is refused once another page cleared the database (see writable).
export function addBlob(databaseName: string, objectStoreName: string, storeName: string, keyText: string, blob: Uint8Array | number[], json?: string | null): Promise<void> {
    return tracked(databaseName, objectStoreName, () => addBlobUnguarded(databaseName, objectStoreName, storeName, keyText, blob, json));
}

export function appendAtTail(databaseName: string, objectStoreName: string, storeName: string, keyText: string, blob: Uint8Array | number[], json: string | null | undefined, uniqueTag: string, expectedTail: string | null | undefined, partitionText?: string | null): Promise<string> {
    return tracked(databaseName, objectStoreName, () => appendAtTailUnguarded(databaseName, objectStoreName, storeName, keyText, blob, json, uniqueTag, expectedTail, partitionText));
}

export function appendBatchAtTail(databaseName: string, objectStoreName: string, storeName: string, keyTexts: string[], blobs: (Uint8Array | number[])[], jsons: (string | null)[], uniqueTags: string[], expectedTail: string | null | undefined, partitionText?: string | null): Promise<string[]> {
    return tracked(databaseName, objectStoreName, () => appendBatchAtTailUnguarded(databaseName, objectStoreName, storeName, keyTexts, blobs, jsons, uniqueTags, expectedTail, partitionText));
}

export function deleteByKey(databaseName: string, objectStoreName: string, storeName: string, keyText: string): Promise<void> {
    return tracked(databaseName, objectStoreName, () => deleteByKeyUnguarded(databaseName, objectStoreName, storeName, keyText));
}

export function clearStore(databaseName: string, objectStoreName: string, storeName: string): Promise<void> {
    return tracked(databaseName, objectStoreName, () => clearStoreUnguarded(databaseName, objectStoreName, storeName));
}

// Used by resync recovery — wipes every record for this storeName only, not the whole
// database (one per-stream database can hold records for more than one storeName, see
// getCompoundKey), by deleting this storeName's key range and its tags. It asks no other page, but they write nothing after it.
async function clearStoreUnguarded(
    databaseName: string,
    objectStoreName: string,
    storeName: string
): Promise<void> {
    const state = hold(databaseName, objectStoreName);
    await wipe(state, storeName);
    state.channel?.postMessage({ kind: "cleared", epoch: state.epoch });
}
