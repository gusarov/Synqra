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

// Who may write to a database, among the pages of one browser.
//
// Every page that uses a database holds the Web Lock "synqra-open:{database}", shared, and writes only while it does. One page clears
// the database only while it holds that lock alone, so no other page's write lands inside the clear. The browser drops a page's locks
// when the page goes away, so a page that dies blocks nobody.
//
// A second lock is the gate, "synqra-gate:{database}". A page passes it, shared, on its way to the first; a clearing page holds it alone
// from before it asks the others until it is done. So whoever let go waits at the gate, and nobody ever queues for the first lock
// behind a clearing page. Chromium would not wake them if the clear were given up: it does not look at a lock's queue again when a
// waiting exclusive request is aborted (seen in 136; Firefox and WebKit do). Hence also: the gate is never queued for exclusively.
//
// A page is in one phase at a time (DatabaseHold.phase):
//
//   phase     has the lock   writes, opens            what it means
//   waiting   no, asked      wait                     opening, or back after letting go: it queues at the gate
//   checking  shared         wait                     compares the database's reset count with the one its copy belongs to
//   holding   shared         go                       normal
//   asking    no, asked      wait                     has the gate alone, let its own hold go, and the others are asked
//   alone     alone          go                       has the gate alone too; clears and refills, at most aloneMilliseconds
//   away      no             wait                     frozen, or in the back/forward cache: it could not answer
//   closed    no             refused                  the page stopped using the database; final, the next use makes a new hold
//
//   event            waiting   checking  holding            asking            alone             away      closed
//   lock granted     checking  -         -                  alone             -                 -         -
//   count compared   -         holding   -                  -                 -                 -         -
//   asked to let go  stays     answers   waiting, or busy   busy              busy              stays     -
//                              once held
//   acquireAlone     once      once      asking, once it    null              null              null      null
//                    held      held      has the gate
//   busy, too late   -         -         -                  waiting           -                 -         -
//   releaseAlone     -         -         -                  -                 waiting           -         -
//   freeze           away      away      away               away              away, stale if    -         -
//                                                                             it had cleared
//   resume           -         -         -                  -                 -                 waiting   -
//   close            closed    closed    closed             closed            closed            closed    -
//
// Three rules keep this true whatever order things finish in:
// - enter() is the only way to change the phase. It lets the last phase's lock go, granted or not, unless the new phase keeps it.
// - Each phase has a turn. Whatever finishes later (a grant, a read, an answer) does nothing once its turn has passed.
// - A write or an open that waits is in one list, woken only by a phase that lets it go on, by closing, or by its time limit.
//
// Stale is apart from the phase and final: another page cleared the database since this page's copy, so this page writes nothing
// more, in any phase, until it is reloaded.
const openLockPrefix = "synqra-open:";
const gateLockPrefix = "synqra-gate:";
// How long a page counts as in use after the person's last input there: it then keeps the database (answers busy).
const inUseMilliseconds = 10_000;
// How long a page may hold the lock alone. A refill is given up long before; past this the page is stuck, and the others go on.
const aloneMilliseconds = 20_000;
// How long a write or an open waits for the lock before it fails: longer than a page may hold it alone.
const waitMilliseconds = 30_000;
// The database's reset count: bumped in the transaction of every clear, kept outside each store's key range so no clear takes it.
const epochKey = "#synqra-epoch";
const staleMessage = "Synqra: another page cleared this local log; this page's copy is gone and it writes nothing more. Reload the page.";

type Phase = "waiting" | "checking" | "holding" | "asking" | "alone" | "away" | "closed";

interface YieldListener {
    invokeMethodAsync<T>(method: string, ...args: unknown[]): Promise<T>;
}

interface ReleaseMessage {
    kind?: string;
    id?: string;
    epoch?: number;
}

interface Waiter {
    readonly go: () => void;
    readonly fail: (error: Error) => void;
}

const holds = new Map<string, DatabaseHold>();
let lastInput = 0;
let lifecycleWatched = false;

function hasLocks(): boolean {
    return typeof navigator !== "undefined" && !!navigator.locks;
}

class DatabaseHold {
    phase: Phase = "waiting";
    epoch: number | null = null; // the reset count this page's copy belongs to; null while it could not be read
    stale = false;
    listener: YieldListener | null = null;
    private turn = 0;
    private request: AbortController | null = null; // the lock request of this phase, until it is granted
    private release: (() => void) | null = null; // lets the granted lock go
    private openGate: (() => void) | null = null; // lets the gate go, held alone while asking and alone
    private readonly waiters = new Set<Waiter>();
    private writes = 0; // writes under way: a page writing is in use
    private alone: { readonly id: string; clearing: boolean } | null = null;
    private endAsking: ((handle: string | null) => void) | null = null;
    private answering: Promise<boolean> | null = null; // the answer to a request to let go, while it is worked out: true, busy
    private owesAnswer = false; // the storage let go, and has not heard yet whether the database was cleared
    private toldStale = false;
    private backAt = 0; // when the page last came back from being away
    private copied = false; // the page held the database before: what it shows is a copy of some reset count's log
    private readonly channel: BroadcastChannel | null;

    constructor(readonly databaseName: string, readonly objectStoreName: string) {
        this.channel = typeof BroadcastChannel === "undefined" ? null : new BroadcastChannel(this.lockName);
        if (this.channel) {
            this.channel.onmessage = event => this.hear(event.data);
        }
        this.wait();
    }

    get lockName(): string {
        return `${openLockPrefix}${this.databaseName}`;
    }

    get gateName(): string {
        return `${gateLockPrefix}${this.databaseName}`;
    }

    private get usable(): boolean {
        return this.phase === "holding" || this.phase === "alone";
    }

    // ---- transitions

    private enter(phase: Phase, keepsLock = false): number {
        if (!keepsLock) {
            this.request?.abort();
            this.release?.();
            this.release = null;
            this.openGate?.();
            this.openGate = null;
        }
        this.request = null;
        this.phase = phase;
        this.turn++;
        if (phase !== "alone") {
            this.alone = null;
            this.endAsking?.(null); // whatever ends the asking, its caller hears so
        }
        return this.turn;
    }

    // Without Web Locks, or where the browser refuses them, a page goes on as if it held the lock shared, as before there were any.
    private wait(): void {
        const turn = this.enter("waiting");
        if (!hasLocks()) {
            this.check();
        } else {
            const request = this.request = new AbortController();
            navigator.locks.request(this.gateName, { mode: "shared", signal: request.signal }, async () => {
                if (turn === this.turn) {
                    await this.takeShared(turn); // at once: a page that holds the first lock alone holds the gate alone too
                }
            }).catch((error: unknown) => this.goWithout(turn, error));
        }
    }

    // Resolves once the lock is granted, not once it is let go.
    private takeShared(turn: number): Promise<void> {
        return new Promise<void>(passed => {
            navigator.locks.request(this.lockName, { mode: "shared" }, () => {
                passed();
                let held: Promise<void> | undefined;
                if (turn === this.turn) {
                    held = new Promise<void>(done => { this.release = done; });
                    this.check();
                }
                return held;
            }).catch((error: unknown) => {
                passed();
                this.goWithout(turn, error);
            });
        });
    }

    private goWithout(turn: number, error: unknown): void {
        if (turn === this.turn) { // else it was aborted, or its page went on
            console.error(`Synqra: the browser refused the lock of ${this.databaseName}; this page goes on without it.`, error);
            this.check();
        }
    }

    // A count that cannot be read counts as moved, once there is a copy: a page that cannot tell must not write. So does a count
    // read now by a page that had none for its copy (the first read failed, and it was away before anyone asked it).
    private async check(): Promise<void> {
        const turn = this.enter("checking", true);
        let now: number | null = null;
        try {
            now = await readEpoch(this.databaseName, this.objectStoreName);
        } catch (error) {
            if (turn === this.turn) {
                console.error(`Synqra: the reset count of ${this.databaseName} could not be read.`, error);
            }
        }
        if (turn === this.turn) {
            this.stale = this.stale || (this.copied && (this.epoch === null || now !== this.epoch));
            this.epoch = now ?? this.epoch;
            this.copied = true;
            this.enter("holding", true);
            this.tellBack();
            this.wake();
        }
    }

    private wake(): void {
        const waiting = [...this.waiters];
        this.waiters.clear();
        waiting.forEach(waiter => waiter.go());
    }

    freeze(): void {
        if (this.phase !== "away" && this.phase !== "closed") {
            this.stale = this.stale || (this.alone?.clearing ?? false); // its copy is the old log's, and the refill was not finished
            this.enter("away");
        }
    }

    resume(): void {
        if (this.phase === "away") {
            this.backAt = Date.now();
            this.wait();
        }
    }

    close(): void {
        if (this.phase !== "closed") {
            this.enter("closed");
            this.channel?.close();
            const waiting = [...this.waiters];
            this.waiters.clear();
            waiting.forEach(waiter => waiter.fail(this.closedError()));
        }
    }

    // ---- writes and opens

    private closedError(): Error {
        return new Error(`Synqra: this page closed ${this.databaseName}; what still waited to be written was not stored.`);
    }

    // Resolves in a phase that lets a write go on; rejects once closed, or when the time is over. Time away does not count unless
    // asked: a frozen page could do nothing with it, and what waited through the freeze has the whole time again once the page is back.
    whenUsable(milliseconds = waitMilliseconds, awayCounts = false): Promise<void> {
        return new Promise<void>((resolve, reject) => {
            if (this.usable) {
                resolve();
            } else if (this.phase === "closed") {
                reject(this.closedError());
            } else {
                const started = Date.now();
                let timer: ReturnType<typeof setTimeout>;
                const end = () => {
                    const left = Math.max(started, this.backAt) + milliseconds - Date.now();
                    if (!awayCounts && this.phase === "away") {
                        timer = setTimeout(end, milliseconds);
                    } else if (!awayCounts && left > 0) {
                        timer = setTimeout(end, left);
                    } else {
                        this.waiters.delete(waiter);
                        reject(new Error(`Synqra: ${this.databaseName} was not to be had within ${milliseconds} ms (${this.phase}); nothing was written.`));
                    }
                };
                timer = setTimeout(end, milliseconds);
                const waiter: Waiter = {
                    go: () => { clearTimeout(timer); resolve(); },
                    fail: error => { clearTimeout(timer); reject(error); },
                };
                this.waiters.add(waiter);
            }
        });
    }

    async write<T>(write: () => Promise<T>): Promise<T> {
        while (!this.usable) {
            await this.whenUsable(); // looked at again: the phase may change before this goes on
        }
        if (this.stale) {
            throw new Error(staleMessage);
        }
        this.writes++; // in one step with the look at the phase, so no letting go comes between
        try {
            return await write();
        } catch (error) {
            throw this.stale ? new Error(`${staleMessage} (${error})`, { cause: error }) : error;
        } finally {
            this.writes--;
        }
    }

    // Another page cleared the database under this page's copy.
    markCleared(): void {
        this.stale = true;
        this.tellBack();
    }

    // Tells the storage, once, that its copy is gone; or, if it let go for another page's clear, that it has the database still.
    private tellBack(): void {
        if (this.stale ? !this.toldStale : this.owesAnswer) {
            this.toldStale = this.stale;
            this.listener?.invokeMethodAsync("CompleteYield", this.stale).catch((error: unknown) => {
                console.error(`Synqra: whether ${this.databaseName} was cleared while this page let go was not told to its storage.`, error);
            });
        }
        this.owesAnswer = false;
    }

    // ---- another page's clear

    // Another page asks every holder to let go, or tells it cleared the database without asking. A busy page says so; letting go needs
    // no answer, the lock tells it. Requests that come together get one answer: the storage is asked once.
    private async hear(message: ReleaseMessage): Promise<void> {
        if (message?.kind === "cleared") {
            const moved = this.epoch === null || (message.epoch !== undefined && message.epoch > this.epoch); // no count read: it cannot tell
            if (this.phase === "holding" && moved) {
                this.markCleared(); // in any other phase it compares the count before it writes again
            }
        } else if (message?.kind === "release-requested" && message.id) {
            this.answering ??= this.decideBusy().finally(() => { this.answering = null; });
            if (await this.answering && this.phase !== "closed") {
                this.channel?.postMessage({ kind: "busy", id: message.id });
            }
        }
    }

    // A page in use keeps the database: one the person is looking at that had input lately, one with writes under way, one whose
    // storage declines. Of two that want to clear it only the one with the gate asks; the other lets go like any page, or is busy.
    private async decideBusy(): Promise<boolean> {
        if (this.phase === "checking") {
            await this.whenUsable().catch(() => undefined); // closed, or away for long: looked at below
        }
        if (this.phase === "holding" && this.epoch === null) {
            await this.learnEpoch();
        }
        const visible = typeof document !== "undefined" && !document.hidden;
        let busy = this.phase === "asking" || this.phase === "alone";
        if (this.phase === "holding") {
            busy = this.epoch === null || this.writes > 0 || (visible && Date.now() - lastInput < inUseMilliseconds) || await this.storageDeclines();
        }
        return busy;
    }

    // The count this page's copy belongs to, read while the page still holds the lock: it lets go only once it has one to compare
    // when it is back, or it could not tell a cleared database from a kept one.
    private async learnEpoch(): Promise<void> {
        const turn = this.turn;
        try {
            const now = await readEpoch(this.databaseName, this.objectStoreName);
            if (turn === this.turn && this.epoch === null) {
                this.epoch = now;
            }
        } catch (error) {
            console.error(`Synqra: the reset count of ${this.databaseName} could not be read; this page keeps the database.`, error);
        }
    }

    private async storageDeclines(): Promise<boolean> {
        const turn = this.turn;
        let declined = false;
        try {
            declined = await this.listener?.invokeMethodAsync<boolean>("RequestYield") ?? false;
        } catch (error) {
            console.error(`Synqra: this page's storage did not answer another page's request to clear ${this.databaseName}; it keeps it.`, error);
            declined = true;
        }
        this.owesAnswer = this.owesAnswer || !declined;
        if (!declined) {
            if (turn === this.turn && this.writes === 0) {
                this.wait(); // at the gate, until the asking page is done or gives up
            } else if (this.usable || this.phase === "asking") {
                declined = true; // a write or a clear of its own began while the storage answered: it keeps the database
                this.tellBack();
            } // else it let go already, or is closed; coming back tells the storage
        }
        return declined;
    }

    // ---- this page's own clear

    // Holds the lock alone: takes the gate, lets this page's own hold go, asks the others, and queues for the lock. The handle of the
    // hold; null when a page is busy, the time is over, or nobody can be asked.
    async acquireAlone(milliseconds: number): Promise<string | null> {
        const until = Date.now() + milliseconds;
        await this.whenUsable(milliseconds, true).catch(() => undefined); // null below
        let handle: string | null = null;
        if (this.phase === "holding" && !this.stale && this.channel && hasLocks()) {
            const turn = this.turn;
            const openGate = await this.closeGate(turn, until);
            if (openGate && turn !== this.turn) {
                openGate(); // let go for another page meanwhile, or closed
            } else if (openGate) {
                handle = await this.askAlone(this.channel, openGate, Math.max(0, until - Date.now()));
            }
        }
        return handle;
    }

    // The gate alone, or null when it was not to be had in time. Never queued for, or the pages behind could be left there (see above):
    // tried, and tried again once whoever holds it has let it go, a page passing at once, a clearing one when it is done.
    private async closeGate(turn: number, until: number): Promise<(() => void) | null> {
        let openGate: (() => void) | null = null;
        const limit = new AbortController();
        const timer = setTimeout(() => limit.abort(), Math.max(0, until - Date.now()));
        try {
            while (!openGate && turn === this.turn && !limit.signal.aborted) {
                openGate = await new Promise<(() => void) | null>((resolve, reject) => {
                    navigator.locks.request(this.gateName, { mode: "exclusive", ifAvailable: true }, lock => {
                        let held: Promise<void> | undefined;
                        if (lock) {
                            held = new Promise<void>(done => resolve(done));
                        } else {
                            resolve(null);
                        }
                        return held;
                    }).catch(reject);
                });
                if (!openGate) {
                    await navigator.locks.request(this.gateName, { mode: "shared", signal: limit.signal }, () => undefined);
                    await new Promise<void>(done => setTimeout(done, 5)); // not in step with another page that tries the same
                }
            }
        } catch (error) {
            if (!limit.signal.aborted) {
                console.error(`Synqra: the browser refused the gate of ${this.databaseName}; nothing is cleared.`, error);
            }
        } finally {
            clearTimeout(timer);
        }
        return openGate;
    }

    private askAlone(channel: BroadcastChannel, openGate: () => void, milliseconds: number): Promise<string | null> {
        return new Promise<string | null>(resolve => {
            const id = `${Date.now()}-${Math.random()}`;
            const turn = this.enter("asking");
            this.openGate = openGate;
            const request = this.request = new AbortController();
            const answers = new BroadcastChannel(this.lockName); // the others' posts, and this page's own on the other instance, which are no answer
            const giveUp = () => {
                if (turn === this.turn) {
                    this.wait();
                }
            };
            const timer = setTimeout(giveUp, milliseconds);
            this.endAsking = handle => {
                this.endAsking = null;
                clearTimeout(timer);
                answers.close();
                resolve(handle);
            };
            answers.onmessage = event => {
                if (event.data?.kind === "busy" && event.data.id === id) {
                    giveUp();
                }
            };
            navigator.locks.request(this.lockName, { mode: "exclusive", signal: request.signal }, () => {
                let held: Promise<void> | undefined;
                if (turn === this.turn) {
                    held = new Promise<void>(done => { this.release = done; });
                    this.goAlone(id);
                }
                return held;
            }).catch((error: unknown) => {
                if (turn === this.turn) {
                    console.error(`Synqra: the browser refused the lock of ${this.databaseName} alone; nothing is cleared.`, error);
                    this.wait();
                }
            });
            channel.postMessage({ kind: "release-requested", id });
        });
    }

    private goAlone(id: string): void {
        this.alone = { id, clearing: false };
        const turn = this.enter("alone", true);
        setTimeout(() => {
            if (turn === this.turn) {
                console.error(`Synqra: this page held ${this.databaseName} alone for ${aloneMilliseconds} ms; the other pages have it again.`);
                this.wait();
            }
        }, aloneMilliseconds);
        this.endAsking?.(id);
        this.wake();
    }

    // False when this page no longer holds the lock alone, at the call or once the clear's transaction began: nothing was cleared.
    async clearAlone(storeName: string, handle: string): Promise<boolean> {
        let cleared = this.phase === "alone" && this.alone?.id === handle;
        if (cleared) {
            cleared = await this.wipe(storeName, this.turn);
        }
        return cleared;
    }

    releaseAlone(handle: string): void {
        if (this.phase === "alone" && this.alone?.id === handle) {
            this.wait();
        }
    }

    // The wipe of a log that cannot be used: it asks no other page, but they write nothing after it (see ifNotCleared).
    async wipeUnasked(storeName: string): Promise<void> {
        await this.write(() => this.wipe(storeName, null));
        this.channel?.postMessage({ kind: "cleared", epoch: this.epoch });
    }

    // Deletes the store's records and tags and moves the reset count, in one transaction; this page goes on with the emptied store.
    // Given a turn, it deletes only while that turn lasts, looked at inside the transaction: opening the database may take long, and
    // a page that lost the lock meanwhile would clear what the others write. Once the transaction runs, a page that takes the lock
    // reads the count behind it. False when nothing was deleted.
    private async wipe(storeName: string, turn: number | null): Promise<boolean> {
        const opened = await connect(this.databaseName, this.objectStoreName);
        const transaction = opened.db.transaction(opened.objectStoreName, "readwrite");
        const collection = transaction.objectStore(opened.objectStoreName);
        let wiped = false;
        let written: number | null = null;
        ifNotCleared(this.databaseName, transaction, collection, now => {
            if (turn === null || turn === this.turn) {
                wiped = true;
                if (this.alone) {
                    this.alone.clearing = true;
                }
                collection.delete(storeRange(storeName));
                collection.delete(storeRange(`${storeName}${tagSuffix}`)); // its tags too, or a resync could not append the same events again
                collection.put({ compoundKey: epochKey, storeName: epochKey, keyText: "", bin: new Uint8Array(0), json: String(now + 1) });
                written = now + 1;
            }
        });
        await completion(transaction);
        this.epoch = written ?? this.epoch; // before any later transaction of this page runs, and before the count is told to the others
        return wiped;
    }
}

// The page's hold of the database, made the first time the database is used, and again after it was closed.
function holdOf(databaseName: string, objectStoreName: string): DatabaseHold {
    let hold = holds.get(databaseName);
    if (!hold) {
        watchLifecycle();
        hold = new DatabaseHold(databaseName, objectStoreName);
        holds.set(databaseName, hold);
    }
    return hold;
}

// Runs a write's requests only while the database is still the one this page's copy belongs to: the reset count is read in the write's
// own transaction, so a clear by any page, one that asked nobody included, is seen before a record lands after it.
function ifNotCleared(databaseName: string, transaction: IDBTransaction, collection: IDBObjectStore, write: (epoch: number) => void): void {
    const request = collection.get(epochKey);
    request.onsuccess = function () {
        const hold = holds.get(databaseName);
        const now = request.result?.json ? Number(request.result.json) : 0;
        if (hold && hold.epoch !== null && now !== hold.epoch) {
            hold.markCleared();
            transaction.abort();
        } else {
            if (hold) {
                hold.epoch = now;
            }
            write(now);
        }
    };
}

// The caller holds the lock. Never behind the phase: the phase may be waiting for this very answer.
async function readEpoch(databaseName: string, objectStoreName: string): Promise<number> {
    const opened = await connect(databaseName, objectStoreName);
    const transaction = opened.db.transaction(opened.objectStoreName, "readonly");
    const record = await finished(transaction, new Promise<{ json?: string } | undefined>((resolve, reject) => {
        const request = transaction.objectStore(opened.objectStoreName).get(epochKey);
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    }));
    return record?.json ? Number(record.json) : 0;
}

// A frozen page cannot answer, and one in the back/forward cache is frozen: it lets go first, and asks for the lock again when it is back.
function watchLifecycle(): void {
    if (!lifecycleWatched && typeof document !== "undefined") {
        lifecycleWatched = true;
        const freeze = () => holds.forEach(hold => hold.freeze());
        const resume = () => holds.forEach(hold => hold.resume());
        document.addEventListener("freeze", freeze);
        document.addEventListener("resume", resume);
        window.addEventListener("pagehide", event => { if (event.persisted) { freeze(); } });
        window.addEventListener("pageshow", event => { if (event.persisted) { resume(); } });
        for (const kind of ["keydown", "pointerdown", "input", "wheel", "touchstart"]) {
            document.addEventListener(kind, () => { lastInput = Date.now(); }, { capture: true, passive: true });
        }
    }
}

// From now on the storage (IndexedDbSharedListener) answers other pages' requests to clear the database, and hears the outcome.
export function listenForYieldRequests(databaseName: string, objectStoreName: string, listener: YieldListener): void {
    holdOf(databaseName, objectStoreName).listener = listener;
}

export function acquireAlone(databaseName: string, objectStoreName: string, milliseconds: number): Promise<string | null> {
    return holdOf(databaseName, objectStoreName).acquireAlone(milliseconds);
}

export async function clearAlone(databaseName: string, objectStoreName: string, storeName: string, handle: string): Promise<boolean> {
    return await holds.get(databaseName)?.clearAlone(storeName, handle) ?? false;
}

export function releaseAlone(databaseName: string, handle: string): void {
    holds.get(databaseName)?.releaseAlone(handle);
}

// A connection once made serves reads in any phase; the first one waits until no other page clears the database.
export async function initialize(databaseName: string, objectStoreName: string): Promise<OpenDb> {
    const hold = holdOf(databaseName, objectStoreName);
    if (!openDatabases.has(databaseName)) {
        await hold.whenUsable();
    }
    return await connect(databaseName, objectStoreName);
}

function connect(databaseName: string, objectStoreName: string): Promise<OpenDb> {
    let opening = openDatabases.get(databaseName);
    if (!opening) {
        opening = openCore(databaseName, objectStoreName);
        openDatabases.set(databaseName, opening);
    }
    return opening;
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
            reject(error); // indexedDB.open itself threw: `opening` is not assigned yet, so it is dropped from the cache below
        }
    });
    // Whatever failed the open, it is not kept: the next call opens again. The callers still get the rejection itself.
    opening.catch(() => {
        if (openDatabases.get(databaseName) === opening) {
            openDatabases.delete(databaseName);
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
    holds.get(databaseName)?.close(); // or this page would go on answering for a database it no longer uses
    holds.delete(databaseName);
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

// Every write waits for this page's hold of the lock and is refused once another page cleared the database (see DatabaseHold).
export function addBlob(databaseName: string, objectStoreName: string, storeName: string, keyText: string, blob: Uint8Array | number[], json?: string | null): Promise<void> {
    return holdOf(databaseName, objectStoreName).write(() => addBlobUnguarded(databaseName, objectStoreName, storeName, keyText, blob, json));
}

export function appendAtTail(databaseName: string, objectStoreName: string, storeName: string, keyText: string, blob: Uint8Array | number[], json: string | null | undefined, uniqueTag: string, expectedTail: string | null | undefined, partitionText?: string | null): Promise<string> {
    return holdOf(databaseName, objectStoreName).write(() => appendAtTailUnguarded(databaseName, objectStoreName, storeName, keyText, blob, json, uniqueTag, expectedTail, partitionText));
}

export function appendBatchAtTail(databaseName: string, objectStoreName: string, storeName: string, keyTexts: string[], blobs: (Uint8Array | number[])[], jsons: (string | null)[], uniqueTags: string[], expectedTail: string | null | undefined, partitionText?: string | null): Promise<string[]> {
    return holdOf(databaseName, objectStoreName).write(() => appendBatchAtTailUnguarded(databaseName, objectStoreName, storeName, keyTexts, blobs, jsons, uniqueTags, expectedTail, partitionText));
}

export function deleteByKey(databaseName: string, objectStoreName: string, storeName: string, keyText: string): Promise<void> {
    return holdOf(databaseName, objectStoreName).write(() => deleteByKeyUnguarded(databaseName, objectStoreName, storeName, keyText));
}

// Used by resync recovery — wipes every record for this storeName only, not the whole
// database (one per-stream database can hold records for more than one storeName, see
// getCompoundKey), by deleting this storeName's key range and its tags. It asks no other page, but they write nothing after it.
export function clearStore(databaseName: string, objectStoreName: string, storeName: string): Promise<void> {
    return holdOf(databaseName, objectStoreName).wipeUnasked(storeName);
}
