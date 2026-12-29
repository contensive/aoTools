using Contensive.BaseClasses;
using System;
using System.Data;
using System.Globalization;
//
namespace Contensive.Addons.Tools.Addons {
    //
    /// <summary>
    /// Test-site lock as an admin-only remote method.
    /// Provides a cross-tester lease so only one tester (agent or human) uses the shared
    /// test site at a time. The lease is held in two site-global properties:
    ///   testLockIntent — a human-visible scratch marker: the id of a tester currently trying to acquire.
    ///   testLockHolder — the authoritative holder, stored as a JSON object.
    /// A lease expires: once expiresUtc is in the past the holder is treated as free.
    ///
    /// Correctness rests on an atomic database compare-and-swap, not on read-then-write:
    ///   * Every lock read is a fresh query against the ccSetup site-property table (not the
    ///     per-request in-memory property cache behind cp.Site.GetText, which only ever reflects
    ///     this request's own writes).
    ///   * Promotion to holder (acquire), extension (renew) and a normal release are each a single
    ///     conditional UPDATE against the exact FieldValue read at the start — only the writer whose
    ///     expected value still matches wins (affected rows > 0). A forced release is unconditional.
    /// testLockIntent is written for human visibility only; it is never relied on for correctness.
    ///
    /// Invoked as an admin remote method. The lock logic was ported verbatim from the
    /// code-reviewed MCP tool (aomcp server/Mcp/Tools/TestLockTools.cs); it is re-homed here
    /// because the /mcp endpoint is OAuth-protected and rejects admin HTTP Basic, while a normal
    /// remote method accepts the admin login so both the human run-script and agents can call it.
    ///
    /// URL:    POST {baseUrl}/TestLockRemoteMethod
    /// Auth:   admin (HTTP Basic admin login; also gated by cp.User.IsAdmin in code).
    /// Args:   action=status|acquire|renew|release, who, jobId, kind, leaseMinutes, force.
    /// Returns a bare JSON object (no {success,message,data} envelope).
    /// </summary>
    public class TestLockRemoteMethod : AddonBaseClass {
        //
        // -- site property names holding the lease
        private const string intentProp = "testLockIntent";
        private const string holderProp = "testLockHolder";
        //
        // -- default and maximum lease length
        private const int defaultLeaseMinutes = 45;
        private const int maxLeaseMinutes = 240;
        //
        // -- cap on the length of free-text identifiers stored in the holder record
        private const int maxIdLength = 200;
        //
        /// <summary>
        /// Authoritative holder record. Property names are lowercase so they serialize to the
        /// exact JSON keys the lock protocol expects. Empty/absent testLockHolder means free.
        /// </summary>
        private class TestLockHolder {
            public string who { get; set; }
            public string jobId { get; set; }
            public string kind { get; set; }
            public string acquiredUtc { get; set; }
            public string expiresUtc { get; set; }
        }
        //
        // ====================================================================================================
        // -- entry point: dispatch on the action argument
        // ====================================================================================================
        //
        public override object Execute(CPBaseClass cp) {
            try {
                //
                // -- admin required (also enforced by <Admin>Yes</Admin> in the collection)
                if (!cp.User.IsAdmin) { return "{\"error\":\"admin required\"}"; }
                //
                string action = cp.Doc.GetTextUnsafe("action").Trim().ToLowerInvariant();
                switch (action) {
                    case "status": return status(cp);
                    case "acquire": return acquire(cp);
                    case "renew": return renew(cp);
                    case "release": return release(cp);
                    default: return cp.JSON.Serialize(new { error = $"unknown action '{action}'; expected status|acquire|renew|release" });
                }
            } catch (Exception ex) {
                cp.Site.ErrorReport(ex);
                return "{\"error\":\"An error occurred in the test-site lock remote method.\"}";
            }
        }
        //
        // ====================================================================================================
        // -- data-layer helpers (fresh reads + compare-and-swap against ccSetup)
        // ====================================================================================================
        //
        /// <summary>
        /// Reads a site property straight from the database (bypassing the per-request cache behind
        /// cp.Site.GetText). Matches the core SitePropertyModel.getValue query exactly. Returns ""
        /// when the row is absent or FieldValue is null.
        /// </summary>
        private static string readRaw(CPBaseClass cp, string name) {
            using (DataTable dt = cp.Db.ExecuteQuery($"select top 1 FieldValue from ccSetup where (active>0)and(name={cp.Db.EncodeSQLText(name)}) order by id")) {
                return dt?.Rows.Count > 0 ? cp.Utils.EncodeTextUnsafe(dt.Rows[0][0]) : "";
            }
        }
        //
        /// <summary>
        /// Ensures the property row physically exists (FieldValue null) so a compare-and-swap UPDATE
        /// has a target. No-op when the row already exists. Never clobbers an existing value.
        /// </summary>
        private static void ensureRow(CPBaseClass cp, string name) {
            cp.Db.ExecuteNonQuery($"if not exists(select 1 from ccSetup where name={cp.Db.EncodeSQLText(name)}) insert into ccSetup (ACTIVE,CONTENTCONTROLID,NAME,FIELDVALUE,ModifiedDate,DateAdded,ccguid,CreatedBy,ModifiedBy) values (1,0,{cp.Db.EncodeSQLText(name)},null,getdate(),getdate(),{cp.Db.EncodeSQLText(Guid.NewGuid().ToString())},0,0)");
        }
        //
        /// <summary>
        /// Atomic compare-and-swap of the holder property: set FieldValue to newRaw only if its current
        /// value still equals expectedRaw. Returns true when exactly the writer whose expected value still
        /// matched wins (affected rows > 0). isnull(...) is applied on both sides because EncodeSQLText("")
        /// emits the SQL literal null, and a freed holder stores null.
        /// </summary>
        private static bool swapHolder(CPBaseClass cp, string expectedRaw, string newRaw) {
            int affected = 0;
            cp.Db.ExecuteNonQuery($"update ccSetup set FieldValue={cp.Db.EncodeSQLText(newRaw)}, ModifiedDate=getdate() where (name={cp.Db.EncodeSQLText(holderProp)})and(isnull(FieldValue,'')=isnull({cp.Db.EncodeSQLText(expectedRaw)},''))", ref affected);
            return affected > 0;
        }
        //
        /// <summary>Unconditionally clears the holder property (forced release only).</summary>
        private static void clearHolderForced(CPBaseClass cp) {
            int affected = 0;
            cp.Db.ExecuteNonQuery($"update ccSetup set FieldValue=null, ModifiedDate=getdate() where (name={cp.Db.EncodeSQLText(holderProp)})", ref affected);
        }
        //
        /// <summary>Writes the human-visible intent marker. Not used for correctness.</summary>
        private static void writeIntent(CPBaseClass cp, string who) {
            try { cp.Site.SetProperty(intentProp, who ?? ""); } catch (Exception ex) { cp.Site.ErrorReport(ex, "testLock: failed writing testLockIntent marker (non-fatal)."); }
        }
        //
        // ====================================================================================================
        // -- parsing / state helpers
        // ====================================================================================================
        //
        /// <summary>
        /// Parses a holder JSON string. Returns null when empty or unreadable. On a parse failure the
        /// exception is reported (so a broken lock is not silently freed without a trace) then treated as free.
        /// Trims and length-caps who/jobId so "jay " and "jay" are the same holder.
        /// </summary>
        private static TestLockHolder parseHolder(CPBaseClass cp, string raw) {
            if (string.IsNullOrWhiteSpace(raw)) { return null; }
            try {
                TestLockHolder holder = cp.JSON.Deserialize<TestLockHolder>(raw);
                if (holder != null) {
                    holder.who = capTrim(holder.who);
                    holder.jobId = capTrim(holder.jobId);
                }
                return holder;
            } catch (Exception ex) {
                cp.Site.ErrorReport(ex, "testLock: testLockHolder JSON was unreadable; treating the lock as free.");
                return null;
            }
        }
        //
        /// <summary>Trims whitespace and caps length so trailing spaces never create a distinct identity.</summary>
        private static string capTrim(string value) {
            if (value == null) { return ""; }
            string trimmed = value.Trim();
            return trimmed.Length > maxIdLength ? trimmed.Substring(0, maxIdLength) : trimmed;
        }
        //
        /// <summary>Normalizes kind: "human" (any case) maps to human, anything else to agent.</summary>
        private static string normalizeKind(string kind) {
            return string.Equals(kind?.Trim(), "human", StringComparison.OrdinalIgnoreCase) ? "human" : "agent";
        }
        //
        /// <summary>Clamps a requested lease to (0, maxLeaseMinutes]; non-positive falls back to the default.</summary>
        private static int clampLease(int leaseMinutes) {
            if (leaseMinutes <= 0) { return defaultLeaseMinutes; }
            return leaseMinutes > maxLeaseMinutes ? maxLeaseMinutes : leaseMinutes;
        }
        //
        /// <summary>
        /// True when the holder is missing, has no who, or its expiresUtc is at/before now.
        /// An unparseable expiresUtc is reported and then treated as expired (safer to free a broken lock).
        /// </summary>
        private static bool isExpired(CPBaseClass cp, TestLockHolder holder, DateTime nowUtc) {
            if (holder == null || string.IsNullOrEmpty(holder.who)) { return true; }
            if (!DateTime.TryParse(holder.expiresUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime expiresUtc)) {
                cp.Site.ErrorReport(new Exception($"testLock: holder expiresUtc '{holder.expiresUtc}' could not be parsed; treating the lock as free."), "testLock expiresUtc parse failure");
                return true;
            }
            return expiresUtc <= nowUtc;
        }
        //
        /// <summary>True when there is a holder with a who and the lease is still in the future.</summary>
        private static bool isActiveHolder(CPBaseClass cp, TestLockHolder holder, DateTime nowUtc) {
            return holder != null && !string.IsNullOrEmpty(holder.who) && !isExpired(cp, holder, nowUtc);
        }
        //
        private static string isoUtc(DateTime value) {
            return value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        }
        //
        // ====================================================================================================
        // -- status
        // ====================================================================================================
        //
        private static string status(CPBaseClass cp) {
            DateTime nowUtc = DateTime.UtcNow;
            TestLockHolder holder = parseHolder(cp, readRaw(cp, holderProp));
            bool hasHolder = holder != null && !string.IsNullOrEmpty(holder.who);
            bool expired = hasHolder && isExpired(cp, holder, nowUtc);
            bool free = !hasHolder || expired;
            return cp.JSON.Serialize(new {
                free,
                holder = hasHolder ? (object)holder : null,
                expired,
                nowUtc = isoUtc(nowUtc)
            });
        }
        //
        // ====================================================================================================
        // -- acquire
        // ====================================================================================================
        //
        private static string acquire(CPBaseClass cp) {
            string who = capTrim(cp.Doc.GetTextUnsafe("who"));
            string jobId = capTrim(cp.Doc.GetTextUnsafe("jobId"));
            string kind = normalizeKind(cp.Doc.GetTextUnsafe("kind"));
            int leaseMinutes = clampLease(cp.Doc.GetInteger("leaseMinutes"));
            //
            if (string.IsNullOrWhiteSpace(who)) { return "{\"error\":\"who parameter is required.\"}"; }
            if (string.IsNullOrWhiteSpace(jobId)) { return "{\"error\":\"jobId parameter is required.\"}"; }
            //
            // -- make sure the holder row exists so the compare-and-swap has a target
            ensureRow(cp, holderProp);
            //
            // -- fresh DB read of the exact value we will compare-and-swap against
            string expectedRaw = readRaw(cp, holderProp);
            TestLockHolder current = parseHolder(cp, expectedRaw);
            DateTime nowUtc = DateTime.UtcNow;
            bool active = isActiveHolder(cp, current, nowUtc);
            //
            // -- someone else holds an unexpired lease: refuse
            if (active && !string.Equals(current.who, who, StringComparison.OrdinalIgnoreCase)) {
                return cp.JSON.Serialize(new { acquired = false, reason = "held", holder = (object)current });
            }
            //
            // -- same-who re-acquire while still active: keep the original acquiredUtc
            string acquiredUtc = isoUtc(nowUtc);
            if (active && string.Equals(current.who, who, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(current.acquiredUtc)) {
                acquiredUtc = current.acquiredUtc;
            }
            //
            var holder = new TestLockHolder {
                who = who,
                jobId = jobId,
                kind = kind,
                acquiredUtc = acquiredUtc,
                expiresUtc = isoUtc(nowUtc.AddMinutes(leaseMinutes))
            };
            string newRaw = cp.JSON.Serialize(holder);
            //
            // -- human-visible marker (not relied on for correctness)
            writeIntent(cp, who);
            //
            // -- atomic promote: only succeeds if FieldValue is still exactly what we read
            if (swapHolder(cp, expectedRaw, newRaw)) {
                return cp.JSON.Serialize(new { acquired = true, holder = (object)holder });
            }
            //
            // -- lost the compare-and-swap: re-read and report who holds it now
            TestLockHolder nowHolder = parseHolder(cp, readRaw(cp, holderProp));
            bool nowActive = nowHolder != null && !string.IsNullOrEmpty(nowHolder.who);
            return cp.JSON.Serialize(new {
                acquired = false,
                reason = nowActive ? "held" : "contended",
                holder = nowActive ? (object)nowHolder : null
            });
        }
        //
        // ====================================================================================================
        // -- renew
        // ====================================================================================================
        //
        private static string renew(CPBaseClass cp) {
            string who = capTrim(cp.Doc.GetTextUnsafe("who"));
            int leaseMinutes = clampLease(cp.Doc.GetInteger("leaseMinutes"));
            if (string.IsNullOrWhiteSpace(who)) { return "{\"error\":\"who parameter is required.\"}"; }
            //
            ensureRow(cp, holderProp);
            string expectedRaw = readRaw(cp, holderProp);
            TestLockHolder current = parseHolder(cp, expectedRaw);
            bool isHolder = current != null && !string.IsNullOrEmpty(current.who) && string.Equals(current.who, who, StringComparison.OrdinalIgnoreCase);
            if (!isHolder) {
                return cp.JSON.Serialize(new { renewed = false, reason = "not-holder", holder = current != null ? (object)current : null });
            }
            //
            var renewed = new TestLockHolder {
                who = current.who,
                jobId = current.jobId,
                kind = current.kind,
                acquiredUtc = current.acquiredUtc,
                expiresUtc = isoUtc(DateTime.UtcNow.AddMinutes(leaseMinutes))
            };
            string newRaw = cp.JSON.Serialize(renewed);
            //
            // -- atomic extend: only the writer whose expected value still matches wins
            if (swapHolder(cp, expectedRaw, newRaw)) {
                return cp.JSON.Serialize(new { renewed = true, holder = (object)renewed });
            }
            //
            // -- lost the compare-and-swap: re-read; the lock changed under us
            TestLockHolder nowHolder = parseHolder(cp, readRaw(cp, holderProp));
            return cp.JSON.Serialize(new { renewed = false, reason = "not-holder", holder = nowHolder != null ? (object)nowHolder : null });
        }
        //
        // ====================================================================================================
        // -- release
        // ====================================================================================================
        //
        private static string release(CPBaseClass cp) {
            string who = capTrim(cp.Doc.GetTextUnsafe("who"));
            bool force = cp.Doc.GetBoolean("force");
            if (string.IsNullOrWhiteSpace(who)) { return "{\"error\":\"who parameter is required.\"}"; }
            //
            ensureRow(cp, holderProp);
            string expectedRaw = readRaw(cp, holderProp);
            TestLockHolder current = parseHolder(cp, expectedRaw);
            bool isHolder = current != null && !string.IsNullOrEmpty(current.who) && string.Equals(current.who, who, StringComparison.OrdinalIgnoreCase);
            //
            if (force) {
                //
                // -- forced release by a non-holder: log who overrode whom
                if (!isHolder && current != null && !string.IsNullOrEmpty(current.who)) {
                    cp.Log.Warn($"test-site lock force-released by '{who}' while held by '{current.who}' (jobId '{current.jobId}').");
                }
                clearHolderForced(cp);
                writeIntent(cp, "");
                return cp.JSON.Serialize(new { released = true });
            }
            //
            // -- normal release requires being the current holder, cleared by compare-and-swap
            if (!isHolder) {
                return cp.JSON.Serialize(new { released = false, reason = "not-holder", holder = current != null ? (object)current : null });
            }
            if (swapHolder(cp, expectedRaw, "")) {
                writeIntent(cp, "");
                return cp.JSON.Serialize(new { released = true });
            }
            //
            // -- lost the compare-and-swap: re-read; someone else changed the lock under us
            TestLockHolder nowHolder = parseHolder(cp, readRaw(cp, holderProp));
            return cp.JSON.Serialize(new { released = false, reason = "not-holder", holder = nowHolder != null ? (object)nowHolder : null });
        }
    }
}
