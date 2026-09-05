# Attachment indexing

Canonical attachment bytes and checksums remain unchanged by text extraction.
The derived memory projection includes bounded UTF-8 text only when decoding is
valid. A byte-limited prefix may end inside a valid UTF-8 character; that incomplete
character is omitted and the truncation is identified. Invalid byte sequences are
not repaired or silently stripped: the attachment contributes metadata only.

Projection version 3 corrects the distinction between incomplete UTF-8 and invalid
trailing bytes. A one-time migration preserves unchanged text-only indexes and
whole-page receipts by promoting version 2 to version 3 without provider calls.
Older attachment-bearing frozen pages, including unfinished pages without receipts,
are invalidated through the existing source-edit reset path. Mixed pages reset as
a whole. Existing version-3 pages and subsequent unfinished pages survive restarts.

The reset preserves canonical transcripts, attachment files and curated audit
history, discards uncurated stale page candidates, and restores retired sources to
the existing background indexing/dreaming queues. That maintenance can consume
provider resources after rollout; the migration itself performs no provider calls.
Attachment-bearing sources are conservatively reprocessed even if their bytes
would produce unchanged output; text-only history avoids needless recomputation.
