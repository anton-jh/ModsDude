# Known issues

What is wrong, unfinished or risky in the code as it is now. Remove an entry in the same change that
fixes it.

## Correctness

**Attributes are missing on older mod versions.** Versions registered before the adapter reported
attributes have none, and nothing backfills them, so attribute search can't find them. This conflicts
with the rule that changes to stored data ship with a backfill.

## Unfinished

**The repo page always shows profiles.** Its profile list and Create button show even when the adapter
has no mod support, where profiles mean nothing.

**Profile history doesn't page.** The server windows revisions with skip and limit, but the client only
shows that there are more (`ProfileHistoryPageViewModel`).

**The usage list pages by offset.** `GetModUsage` uses an offset cursor, so a page can skip or repeat
rows if usage changes between requests.

## Risks and traps

**A sign-up holds its codes before its email is confirmed.** The invite uses and the trust code are
redeemed at sign-up. An account whose email is never confirmed keeps them anyway.

**A sign-in dropped by a cancelled user switch stays valid.** The client forgets its refresh token, but the
server doesn't hear of it, so the token works until it expires.

**Token certificates are replaced by hand.** They expire after two years, and nothing warns before then.
Replacing them signs every user out.

**User tags can collide.** `UserTag` is four digits derived from the ID, so two users with the same name
can, rarely, also share a tag.

**Invite codes are stored in plain text.** Only their creator can read them, but anyone with database
access can too. Accepted for now, because codes are revocable and can be limited by time and uses.

**Value objects order in SQL but don't compare.** EF translates `OrderBy` on a value-object column, but
not `<` or `>` against one. Compare the underlying value, as the mod feed does with its plain `long`
sequence.

## Hygiene

- Some pages read detail data straight from the API instead of a store, so the change poll doesn't
  update it: savegame snapshots and check-outs, mod dependents, the editor's pins and ignore list, and
  archived profiles.
- Time types are mixed: `ITimeService` returns `DateTime`, while some entities use `DateTimeOffset`.
- Several long type comments repeat explanations that now live in these docs, for example on
  `ModImportService` and `ProfileModUpdates`.
