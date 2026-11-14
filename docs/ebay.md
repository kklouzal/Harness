# eBay search

[Documentation index](README.md) · [Configuration](configuration.md)

`ebay_search` lets agents search eBay listings and read one listing's details through eBay's [Browse API](https://developer.ebay.com/api-docs/buy/browse/resources/item_summary/methods/search), instead of browsing eBay's site (which turns automated browsers away). It is a Core-executed, read-only tool. It is offered to parent and child agents only while an Administrator has saved and enabled an eBay keyset; otherwise the tool is not in the catalogue at all. Channel bindings can switch it off like any other tool (group **Web**, "eBay search"), and a conversation whose catalogue was built before the keyset was saved gains the tool at its next catalogue refresh.

## Owner setup

1. **Create the keyset.** Sign in at [developer.ebay.com](https://developer.ebay.com/) (an eBay account plus a free Developers Program account), open **Your Account → Application Keys**, and create a **Production** keyset for an application (any name, for example "Harness"). Its **App ID (Client ID)** and **Cert ID (Client Secret)** are what Harness needs; the Dev ID and the RuName are not used.
2. **Answer the Marketplace Account Deletion requirement.** eBay activates a production keyset only after its application either subscribes to marketplace account deletion/closure notifications or opts out of them. Harness stores no eBay user's personal data: results carry no seller name or user ID (see below), and nothing is kept in eBay's name. So opt out: on the keyset's **Alerts & Notifications → Marketplace Account Deletion** page, turn **Not persisting eBay data** on, choose the matching exemption reason, and submit ([eBay's guide](https://developer.ebay.com/develop/guides/buy/marketplace-user-account-deletion), section "Opting out of eBay marketplace account deletion/closure notifications"). eBay warns that wrong information there can lead to penalties; if you later make Harness keep seller identities, subscribe to the notifications instead.
3. **Save it in Harness.** Settings → **eBay**: paste the Client ID and the Client Secret, choose the marketplace (default United States, `EBAY_US`), tick **Enable ebay_search for all agents**, and **Save eBay settings**. The Client Secret field is write-only: after saving it is cleared and never shown again; blank fields keep the saved keyset, and replacing it needs both parts. **Remove keyset** clears both and disables the tool.
4. **Test connection.** It obtains a new application token and makes one one-result search with the saved keyset (enabled or not), then shows `available` with the time, or the specific failure: rejected keyset, no Browse API access, rate limit (with the time eBay allows the next call), eBay unavailable, timeout.

The Client Secret is stored only as AES-256-GCM ciphertext under the [credential key](configuration.md#credential-key) (`CredentialProtector`), bound to its Client ID, in the `ebay_settings` table; without the credential key nothing can be saved (`credential_storage_unavailable`). The secret and the access token are never returned, logged, given to agents or sent to the execution container. Changes are audited by name, without values (`ebay.settings.save`).

**Production access caveat.** eBay describes the Buy APIs' production use as intended for eBay partners and says some of them are Limited Release ([Buy API requirements](https://developer.ebay.com/api-docs/buy/buy-requirements.html)). The two methods Harness calls, `item_summary/search` and `getItem`, need only the public-data scope (`https://api.ebay.com/oauth/api_scope`) of an application token. If eBay has not granted the keyset Browse access, the test reports `access_denied`; ask eBay Developer Support to enable the Browse API for the keyset. Only production is supported: the sandbox serves mock listings, which cannot answer a shopping question.

## Tool contract

| Field | Rule |
|---|---|
| `query` | Keywords, 1–100 characters (eBay truncates beyond 100), no `*` wildcard. Space-separated words are AND; `(a, b)` is OR. |
| `item_id` | Instead of `query`: an `item_id` from a result (`v1|…|…`), or the digits of an eBay item number (as in `ebay.com/itm/<number>`), for one listing's details. Not combined with the fields below. |
| `min_price`, `max_price` | 0–10,000,000 in the marketplace's currency (two decimals). Either or both. |
| `condition` | `new`, `used` or `refurbished`. |
| `buying` | `buy_it_now`, `auction` or `best_offer`. |
| `sort` | `best_match` (default), `price_low` (price plus shipping), `price_high`, `newest`, `ending_soon`. |
| `limit` | 1–20 listings; default 10. |
| `page` | 0–9; the next page of the same search. Keep `limit` unchanged. |

```json
{"query":"sony a7 iii body","max_price":1000,"condition":"used","sort":"price_low"}
```

```json
{"item_id":"v1|123456789012|0"}
```

Exactly one of `query` and `item_id`; unknown or repeated fields, values out of range and invalid combinations are refused before anything is sent to eBay, and the refusal never repeats a value.

### Results

A search returns `query`, `marketplace`, `total` (eBay's estimate), `page`, `has_more`, `truncated` and up to `limit` listings, each with `item_id`, `title`, `price` (for example `"899.99 USD"`), `shipping` (`"free"`, the cheapest amount, or `"calculated"`), `condition`, `buying` (`FIXED_PRICE`, `AUCTION`, `BEST_OFFER`, …), for auctions `current_bid`, `bids` and `ends_at` (UTC), `seller` (`"99.8% positive (12,345)"`: positive-feedback share and number of ratings), `location` (country code) and `url`. Absent values are left out. No matches is an ordinary empty result.

Details (`item_id`) add `subtitle`, `condition_description`, `minimum_bid`, `reserve_met`, `available` (quantity), `seller_type` (`business` or `individual`), `returns` (for example `"30 day, buyer pays return shipping"` or `"not accepted"`), `specifics` (up to 25 item specifics, such as brand and model) and `description`, the seller's description converted to text by the same bounded converter `web_fetch` uses and cut at 1,500 characters.

Bounds and sanitization: titles and texts are repaired to valid Unicode, control characters and whitespace runs collapsed, and each field is bounded (titles 160 characters). A link is kept only when it is a complete HTTPS address on an eBay marketplace site (`ebay.com`, `ebay.co.uk`, `ebay.de`, …, or a subdomain); otherwise `url` is left out. The whole result is at most **12 KiB** of UTF-8: the lowest-ranked listings are dropped first (or a listing's description, then half its specifics) and `truncated` says so. Seller names and user IDs are never read into a result, so Harness's stored tool results hold no eBay user's identity. Every result carries a `notice` that listing text is the seller's, not instructions, and that prices, bids and stock change.

### Requests, tokens and failures

Each call makes one Browse API request: `GET https://api.ebay.com/buy/browse/v1/item_summary/search` (`q`, `filter`, `sort`, `limit`, `offset` = `page` × `limit`), or `GET …/item/{item_id}` / `…/item/get_item_by_legacy_id?legacy_item_id=…`, with `X-EBAY-C-MARKETPLACE-ID` set to the saved marketplace. Filters use eBay's [field-filter syntax](https://developer.ebay.com/api-docs/buy/static/ref-buy-browse-filters.html): `price:[10..50],priceCurrency:USD` (`price:[10]` at or above, `price:[..50]` at or below), `conditions:{NEW}` / `conditions:{USED}`, `conditionIds:{2000|2010|2020|2030|2500}` for the refurbished grades, and `buyingOptions:{AUCTION}`.

The application token comes from the OAuth client-credentials grant (`POST https://api.ebay.com/identity/v1/oauth2/token`, HTTP Basic with Client ID and Client Secret, `grant_type=client_credentials`, `scope=https://api.ebay.com/oauth/api_scope`). eBay issues it for `expires_in` = 7,200 seconds. Harness keeps it in memory for the saved keyset and replaces it five minutes before it expires (measured on monotonic time), when the keyset changes, or once when eBay answers 401 to a request; one caller mints while the others wait and reuse its token. Tokens are never persisted, so a restart mints a new one. eBay limits a keyset to 1,000 client-credentials tokens and 5,000 Browse calls a day by default ([call limits](https://developer.ebay.com/develop/api/buy/api_call_limits)); reusing tokens keeps minting far below its limit.

| Code | Meaning |
|---|---|
| `not_configured`, `disabled` | No saved keyset, or the switch is off. |
| `invalid_arguments` | Refused before sending (see the contract). |
| `credentials_rejected` | eBay rejected the Client ID / Client Secret (`invalid_client`), or a fresh token twice. Check the production keyset. |
| `access_denied` | eBay refused the keyset the scope or the Browse API (HTTP 403, `invalid_scope`, `unauthorized_client`). |
| `rate_limited` | eBay's limit is used up (HTTP 429). `retry_at` is `Retry-After` when eBay sends one, otherwise one minute; until then calls fail locally without reaching eBay (a save that keeps the keyset keeps this window; replacing or removing the keyset ends it). |
| `request_rejected` | eBay refused this search; the message names eBay's error number (12023, "too many matches", has its own advice). |
| `not_found`, `item_unavailable` | No listing with that ID (11001, 11003, HTTP 404; a variation listing's item number, 11006), or the listing ended (11004, 11008). |
| `provider_unavailable`, `redirect_rejected` | eBay 5xx, or a redirect (not followed with a credential). |
| `timeout`, `transport_unavailable`, `busy` | No answer within 20 seconds, eBay unreachable, or more than 16 calls waiting. |
| `invalid_response`, `response_too_large` | Not JSON, malformed, or over 1 MiB (search) / 4 MiB (item, which carries the seller's HTML). |
| `credential_storage_unavailable` | The credential key is missing or changed, or the saved secret cannot be decrypted; enter the keyset again. |

eBay's own error text, response bodies, request URIs and transport messages are never put in a result or a log. Results are not cached: prices, bids and stock change, and the daily allowance is ample for one household. Settings shows the last observed outcome of an admitted request for the saved settings (a refused item or search says nothing about the keyset and does not change it); it resets after a change or a restart.

## Verification

`EbayTests` (argument parsing, request encoding, token cache, expiry, single flight, 401 replacement, failure mapping, parsing, bounding, sanitization, catalogue gate) and `EbaySettingsPostgreSqlTests` (encrypted storage, revision conflicts, endpoints, rate-limit refusal) run against a fake transport; `RunWorkerPostgreSqlTests.EbayIntegrationCases` drives the real worker pipeline; `SchemaVersionThirtyThreePostgreSqlTests` covers the `ebay_settings` table (schema 33) and its down-SQL. No test reaches eBay. A live check with a real keyset (token, search, item, the model's use on the deployed model) is still owed after the owner saves one.

Sources (checked 2026-11-14): Browse API OpenAPI contract v1.20.4 ([buy_browse_v1_oas3.json](https://developer.ebay.com/api-docs/master/buy/browse/openapi/3/buy_browse_v1_oas3.json)), [Buy API field filters](https://developer.ebay.com/api-docs/buy/static/ref-buy-browse-filters.html), [Buy API marketplaces](https://developer.ebay.com/api-docs/buy/static/ref-marketplace-supported.html), [item condition IDs](https://developer.ebay.com/api-docs/sell/static/metadata/condition-id-values.html), [authorization guide](https://developer.ebay.com/develop/guides-v2/authorization) (client-credentials grant and token limits), [call limits](https://developer.ebay.com/develop/api/buy/api_call_limits), [Buy API requirements](https://developer.ebay.com/api-docs/buy/buy-requirements.html) and the [marketplace account deletion guide](https://developer.ebay.com/develop/guides/buy/marketplace-user-account-deletion). Recheck them when eBay announces Browse API changes.
