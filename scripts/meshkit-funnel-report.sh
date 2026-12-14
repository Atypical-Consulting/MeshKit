#!/usr/bin/env bash
# MeshKit funnel report — read-only, aggregate-only.
#
# Produces every figure ATY-48 asks for in one pass: accounts, release subscribers,
# sample downloads, follow-up opt-ins and sends, pending/paid orders, revenue by
# currency, sample-users-who-bought, the follow-up promotion-code yes/no, and the
# nginx traffic window.
#
# Run on the MeshKit host (the VPS in DEPLOYMENT.md). Nothing here writes to the
# live database, and nothing here prints a secret value or a customer email
# address — only counts, sums, slugs, timestamp bounds and one YES/NO.
#
#   sudo bash meshkit-funnel-report.sh
#
# Paste the whole output onto ATY-48. It is safe to paste verbatim.

set -uo pipefail

DB_SRC="${MESHKIT_DB:-/opt/meshkit/data/meshkit.db}"
ENV_FILE="${MESHKIT_ENV:-/opt/meshkit/.env}"
NGINX_LOG="${MESHKIT_NGINX_LOG:-/var/log/nginx/access.log}"
SNAP_DIR="$(mktemp -d)"
SNAP="$SNAP_DIR/meshkit-snapshot.db"
trap 'rm -rf "$SNAP_DIR"' EXIT

echo "=============================================================="
echo " MeshKit funnel report"
echo " generated : $(date -u '+%Y-%m-%dT%H:%M:%SZ') (UTC)"
echo " database  : $DB_SRC"
echo "=============================================================="
echo

# ---------------------------------------------------------------- snapshot ----
# Copy rather than query in place: cp only reads the source, so the live
# database is never opened for write and never locked. The -wal/-shm siblings
# are copied too when present, otherwise committed-but-uncheckpointed
# transactions would be invisible in the snapshot.
if [ ! -r "$DB_SRC" ]; then
  echo "FATAL: cannot read $DB_SRC (run as a user that can, e.g. via sudo)."
  exit 1
fi
cp "$DB_SRC" "$SNAP" || { echo "FATAL: snapshot copy failed."; exit 1; }
for sib in "$DB_SRC-wal" "$DB_SRC-shm"; do
  [ -f "$sib" ] && cp "$sib" "$SNAP${sib##*"$DB_SRC"}"
done
echo "snapshot : $(wc -c < "$SNAP" | tr -d ' ') bytes copied (source untouched)"
echo "integrity: $(sqlite3 "$SNAP" 'PRAGMA quick_check;' 2>&1 | head -1)"
echo

# ------------------------------------------------------------------ figures ----
# OrderStatus is an int enum: 0=Pending, 1=Paid, 2=Failed (src/MeshKit.Web/Data/Order.cs).
# AmountTotal is Stripe minor units (cents) — Price(1900,"eur") is EUR 19.00.
# Currency is lower-cased defensively so 'eur' and 'EUR' can never split into
# two buckets the way the dashboard's raw GroupBy would.
sqlite3 "$SNAP" <<'SQL'
.mode list
.separator " | "
.headers off

SELECT 'accounts',                     COUNT(*) FROM AspNetUsers;
SELECT 'release_subscribers',          COUNT(*) FROM AspNetUsers WHERE NewReleaseOptIn = 1;
SELECT 'sample_downloads',             COUNT(*) FROM SampleDownloads;
SELECT 'sample_people_distinct',       COUNT(DISTINCT UserId) FROM SampleDownloads;
SELECT 'followup_optins_downloads',    COUNT(*) FROM SampleDownloads WHERE FollowUpOptIn = 1;
SELECT 'followup_optins_people',       COUNT(DISTINCT UserId) FROM SampleDownloads WHERE FollowUpOptIn = 1;
SELECT 'followups_sent',               COUNT(*) FROM SampleDownloads WHERE FollowUpOptIn = 1 AND FollowUpSentAt IS NOT NULL;
SELECT 'orders_pending',               COUNT(*) FROM Orders WHERE Status = 0;
SELECT 'orders_paid',                  COUNT(*) FROM Orders WHERE Status = 1;
SELECT 'orders_failed',                COUNT(*) FROM Orders WHERE Status = 2;
SELECT 'entitlements',                 COUNT(*) FROM Entitlements;

-- Sample -> purchase, both terms, so the rate always carries its denominator.
SELECT 'sample_people_who_bought',
       (SELECT COUNT(*) FROM (SELECT DISTINCT s.UserId FROM SampleDownloads s
                              WHERE EXISTS (SELECT 1 FROM Entitlements e WHERE e.UserId = s.UserId)));

-- Revenue, minor units and major units, per currency. Paid orders only.
SELECT 'revenue_' || LOWER(Currency) || '_minor', SUM(AmountTotal)
  FROM Orders WHERE Status = 1 GROUP BY LOWER(Currency);
SELECT 'revenue_' || LOWER(Currency) || '_major', printf('%.2f', SUM(AmountTotal) / 100.0)
  FROM Orders WHERE Status = 1 GROUP BY LOWER(Currency);
SELECT 'revenue_total_eur_major',
       printf('%.2f', COALESCE((SELECT SUM(AmountTotal) FROM Orders
                                WHERE Status = 1 AND LOWER(Currency) = 'eur'), 0) / 100.0);

-- The window each figure covers. Accounts cannot be windowed: ASP.NET Identity
-- keeps no creation timestamp on the user row.
SELECT 'window_first_order', COALESCE(MIN(CreatedAt), '(no orders)') FROM Orders;
SELECT 'window_last_order',  COALESCE(MAX(CreatedAt), '(no orders)') FROM Orders;
SELECT 'window_first_sample', COALESCE(MIN(DownloadedAt), '(no samples)') FROM SampleDownloads;
SELECT 'window_last_sample',  COALESCE(MAX(DownloadedAt), '(no samples)') FROM SampleDownloads;
SELECT 'window_accounts', 'all-time (no creation timestamp on the user row)';

-- Per pack. Slugs are catalog identifiers, not customer data.
.print ""
.print "-- per pack: slug | paid | revenue_minor | currency | samples | sample_people"
SELECT o.PackSlug, COUNT(*), SUM(o.AmountTotal), LOWER(o.Currency), '-', '-'
  FROM Orders o WHERE o.Status = 1 GROUP BY o.PackSlug ORDER BY COUNT(*) DESC;
SELECT s.PackSlug, '-', '-', '-', COUNT(*), COUNT(DISTINCT s.UserId)
  FROM SampleDownloads s GROUP BY s.PackSlug ORDER BY COUNT(*) DESC;

.print ""
.print "-- release announcements: pack | sent_at | recipients"
SELECT PackSlug, SentAt, Recipients FROM PackAnnouncements ORDER BY Id DESC;
SQL

# --------------------------------------------------- follow-up promo code ----
# YES/NO only. The value is never read into a variable that gets printed.
echo
echo "-- sample follow-up promotion code --"
if [ -r "$ENV_FILE" ]; then
  awk -F '=' '
    /^[[:space:]]*MESHKIT__SAMPLEFOLLOWUP__PROMOTIONCODE[[:space:]]*=/ {
      v = substr($0, index($0, "=") + 1)
      gsub(/^[[:space:]]*["'"'"']?|["'"'"']?[[:space:]]*$/, "", v)
      found = 1
      print "env_file_promotion_code_set | " (v == "" ? "NO (present but empty)" : "YES")
    }
    END { if (!found) print "env_file_promotion_code_set | NO (key absent)" }
  ' "$ENV_FILE"
else
  echo "env_file_promotion_code_set | UNKNOWN (cannot read $ENV_FILE)"
fi

# The env file is what an operator edits; the container's own environment is what
# the running app actually reads. Check both — they can disagree after an edit
# with no recreate.
if command -v docker >/dev/null 2>&1; then
  svc="$(docker compose -f /opt/meshkit/docker-compose.yml ps --services 2>/dev/null | head -1)"
  if [ -n "${svc:-}" ]; then
    echo "container_promotion_code_set | $(docker compose -f /opt/meshkit/docker-compose.yml \
      exec -T "$svc" sh -c 'if [ -n "${MESHKIT__SAMPLEFOLLOWUP__PROMOTIONCODE:-}" ]; then echo YES; else echo NO; fi' \
      2>/dev/null || echo 'UNKNOWN (exec failed)')"
  fi
fi

# --------------------------------------------------------- nginx traffic -----
echo
echo "-- store traffic (nginx) --"
if [ ! -r "$NGINX_LOG" ]; then
  echo "traffic | UNAVAILABLE (cannot read $NGINX_LOG)"
else
  # Report the window the log actually covers. Rotation means this is usually
  # NOT since-launch; do not extrapolate from it.
  echo "log_file          | $NGINX_LOG"
  echo "log_lines         | $(wc -l < "$NGINX_LOG" | tr -d ' ')"
  echo "log_first_request | $(head -1 "$NGINX_LOG" | grep -oE '\[[^]]+\]' | head -1)"
  echo "log_last_request  | $(tail -1 "$NGINX_LOG" | grep -oE '\[[^]]+\]' | head -1)"
  ls -1 "${NGINX_LOG%/*}"/access.log* 2>/dev/null | sed 's/^/rotated_sibling   | /'

  # The log may be shared between vhosts, so MeshKit's own lines must be
  # isolated per line. Whether that is possible depends on the log_format: if it
  # carries no $host there is nothing to filter on. Detect which case we are in
  # first and label the counts accordingly, rather than silently reporting
  # another site's traffic as MeshKit's.
  # No "|| echo 0": grep -c already prints 0 on no-match and merely exits 1,
  # so the fallback appended a second line and broke the numeric test.
  host_lines=$(grep -c 'meshkit' "$NGINX_LOG" 2>/dev/null)
  host_lines=${host_lines:-0}
  if [ "$host_lines" -gt 0 ]; then
    scope="meshkit vhost only ($host_lines matching lines)"
    filter=1
  else
    scope="ALL VHOSTS -- log_format carries no \$host, so these counts are NOT MeshKit-only"
    filter=0
  fi
  echo
  echo "-- hits by path (GET, assets excluded) --"
  echo "scope             | $scope"
  awk -v filter="$filter" '
    # Per-line guard. The earlier version latched a flag on the first matching
    # line and then counted every later line regardless of vhost, which
    # over-counted on a shared log.
    filter == 1 && $0 !~ /meshkit/ { next }
    # Two constraints this program keeps. Neither of them is "no backslashes" --
    # the regexes below use them freely, and so do the $( ) continuations above.
    # (1) No printf or format string anywhere in this script carries a backslash
    #     followed by the letter n. That exact pair is the ONE sequence a
    #     Paperclip document body converts into a real newline, which corrupts
    #     the copy extracted from the runbook document on ATY-48. Verified
    #     2026-10-01: backslash-t, backslash-slash and backslash-quote survive
    #     the round-trip untouched, and doubling the backslash does not escape
    #     it. So a double quote comes from %c 34 and newlines come from ORS.
    # (2) No apostrophe inside this single-quoted awk program, or it would close
    #     the quote and break the shell. Apostrophes elsewhere in the script are
    #     fine -- the promo-code awk block above uses the '"'"' dance for one.
    # The sha256 in the runbook is the only real guarantee: check it after any
    # edit rather than trusting either rule.
    BEGIN { q = sprintf("%c", 34) }
    {
      req = ""
      for (i = 1; i <= NF; i++) if ($i == q "GET") { req = $(i+1); break }
      if (req == "") next
      sub(/\?.*$/, "", req)
      if (req ~ /\.(css|js|png|jpg|jpeg|svg|webp|ico|woff2?|map|glb|zip)$/) next
      if (req == "/")                      c["/"]++
      else if (req == "/packs")             c["/packs"]++
      else if (req ~ /^\/packs\//)          c["/packs/*"]++
      else if (req == "/free-3d-models")    c["/free-3d-models"]++
      else if (req ~ /^\/3d-models/)        c["/3d-models*"]++
      else                                  c["(other)"]++
      total++
    }
    END {
      # Fixed bucket order: deterministic output, and no dependency on gawk-only
      # asorti() -- the host may well have mawk.
      split("/ /packs /packs/* /free-3d-models /3d-models* (other)", order, " ")
      for (i = 1; i <= 6; i++) printf "%-18s| %d%s", order[i], c[order[i]] + 0, ORS
      printf "%-18s| %d%s", "TOTAL(counted)", total + 0, ORS
    }
  ' "$NGINX_LOG"
  echo
  echo "NOTE: a referer containing 'meshkit' would also match the vhost filter."
  echo "Treat these as upper bounds, and report the log window above, not a"
  echo "since-launch figure -- rotation means the log rarely covers launch."
fi

echo
echo "=============================== end =========================="
