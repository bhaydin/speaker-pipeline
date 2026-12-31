# Speaker Pipeline dashboard and ChatGPT integration

Use the **Speaker Pipeline — Dashboard** to manage opportunities, review CFP deadlines, prioritize submissions, and track outcomes. Use the private **Speaker Pipeline — ChatGPT Integration** to connect a Microsoft account for ordinary chats and the Conference Planning project. Both interfaces work with the same pipeline in Azure. Each has its own sign-in.

## Production entry points

| Interface | Authoritative destination | How to open it |
|---|---|---|
| Dashboard | The Site's configured `PIPELINE_ORIGIN` plus `/dashboard/` | Choose **Open Speaker Pipeline Dashboard** on the private Site, including before connecting Microsoft. Sign in on the dashboard when prompted. |
| ChatGPT Integration | The published private Site's `SITE_ORIGIN` plus `/` | Open the private Site in its ChatGPT workspace, or choose **Manage ChatGPT Integration** on the signed-in dashboard. |

During release, compare `PIPELINE_ORIGIN` with the production App Service hostname and `SITE_ORIGIN` with the Site's published URL. Configure the API's server-side `Dashboard__IntegrationOrigin` with that same Site origin. Supply exact HTTPS origins without a trailing slash. Keep deployment-specific URLs in runtime configuration. Only the verified dashboard owner receives the private Site link.

## Talk evidence for planning

Use `list_talks` for existing submission slugs. The read-only `get_talk_evidence` tool uses
`GET /v1/planning/talks/evidence` with the same delegated owner authorization.
Search by `text` for a current or previous title, ID or slug. A catalog talk can have
zero or several legacy slugs. Ask the owner to resolve ambiguity before recording a submission.

Supply one exact `talkId` or `talkSlug` for details. Check the catalog generation and
`checkedAtUtc` across pages. Restart if the generation changes. The default page size
is 10, with a maximum `limit` of 20. Use `offset` to continue matches or each detail
collection (versions, deliveries and linked public artifacts) at its `nextOffset`.
The current version is first. Source revisions describe the material checked at sync.

Treat missing evidence as unknown. If the catalog is unavailable, legacy identities remain
readable and detailed evidence is null. A planned engagement remains planned until verified.
An earlier delivery, abstract, eligible status or linked deck cannot establish that the
current version or a demonstration is ready. Keep source details in the private planning session.

## Version and format readiness

Use `get_talk_readiness` with the exact catalog talk and version, proposed format,
duration in minutes and relevant asset revisions. An absent assessment is unknown.
If the checked assets change, inspect the prior evidence and reassess before reuse.
Use the returned `previousAssessmentId` as `historyId` for an earlier assessment.

Use `assess_talk_readiness` only on an explicit owner assessment. Include the
generation from the read and the current assessment ETag for a revision. Keep
content preparation, demonstration validation, rehearsal and completed delivery
distinct. Record the tested environment and dependencies for each successful
demo. Include a basis and uncertainty with any effort estimate.

Link recordings and lessons only to confirmed completed deliveries of the
specified talk version. Keep the original provenance, date, audience context
and whether the lesson was inferred. A readiness assessment never records a
submission or changes scoring eligibility.

## Talk registration and submission history

Use `register_talk` after the owner resolves which existing identity to map or
which new concept to register. For a new concept leave an unknown lane unclassified.
Preserve the exact submitted copy and confirmed form selections with
`record_submission`. Owner approval of a draft alone is insufficient.
Give each confirmed proposal a stable submission ID and use `reconcile_submissions`
to find missing or interrupted sessions before a retry. See
[planning identity and recovery](planning-identity.md).

Use `list_edition_reviews` to inspect ambiguous discovery candidates.
Use `resolve_edition_review` only after the owner selects an existing edition,
a new slug or dismissal. Refresh both versions before retrying a conflicted attachment.

## Hosting and identity

Personal Pro supports read/fetch on externally hosted custom MCP connections. A private Site can publish a plugin with write tools. This release uses the Site for the transport and the existing Azure API and discovery Function for all business operations. The older Azure Functions MCP adapter remains usable locally. [Site-hosted plugins](https://help.openai.com/en/articles/20001547-hosting-a-plugin-with-chatgpt-sites) · [Custom connections](https://help.openai.com/en/articles/12584461-connecting-custom-mcp-servers-in-chatgpt)

The Site identifies callers using the platform's site-scoped authenticated user ID. The speaker opens the private Site and signs in to Microsoft. The authorization-code flow selects an account and uses PKCE. The API validates a v2 access token's signature, issuer, audience, expiry, client, delegated `Planning.Manage` scope and the dashboard owner's tenant and object ID. Its business commands derive the audit actor from that token. An account with machine API access or a dashboard cookie alone cannot enter this interface.

The Site's private `BUCKET` holds only login state and encrypted, per-user OAuth grants. The server binds each encrypted value to its Site user, consumes sign-in state once, and conditionally updates renewed credentials. A user can disconnect from the Site. New tools and changes to access require publishing a reviewed private Site version.

To connect ChatGPT, open the integration and choose the Microsoft work or school account that owns the pipeline. If Microsoft offers another account, select **Use another account**. A verified connection shows an account label when Microsoft supplies one. **Expected owner** is a configured sign-in hint. If verification is temporarily unavailable, retry. If the grant has expired, reconnect from the integration home page.

Switch or disconnect the ChatGPT account on the integration page. Switch accounts or sign out of the dashboard using its account controls. Signing out of either interface leaves the other session independent.

## Release and rollback

1. Preview the two single-tenant registrations using [the identity setup script](../scripts/configure-planning-identity.ps1) with the personal subscription ID, dashboard owner tenant ID and exact private Site origin. Verify the target before applying. The API exposes the delegated scope `Planning.Manage`. The Site client requests that scope and uses `/oauth/complete` on the private Site as its web callback. Verify both application IDs.
2. Configure the API's `Planning__Audience` (resource application ID), `Planning__ClientId` (Site application ID), and the existing dashboard owner settings. Supply `Planning__IngestEndpoint` for the discovery Function and `Planning__IngestFunctionKey` as a Key Vault reference to a function-specific key. Keep the feature disabled until the tested API and agents are deployed.
3. Set Site runtime values `SITE_ORIGIN`, `PIPELINE_ORIGIN` (HTTPS origins without a trailing slash), `ENTRA_TENANT_ID`, `PLANNING_AUDIENCE`, and `ENTRA_CLIENT_ID`. The optional private setting `PLANNING_OWNER_LOGIN` displays the expected Microsoft address on the signed-in Site. Azure verifies the owner's tenant and object ID. Configure `ENTRA_CLIENT_SECRET` and a random 32-byte base64url `GRANT_ENCRYPTION_KEY` as secrets. Protect the encryption key across releases. Changing it requires existing users to reconnect.
4. For Azure changes, deploy successful main CI artifacts through the manual production workflow. For a Site update, extract the successful main build's `planning-site.zip` into the registered private Site source checkout. Preserve the Site's private `.openai/hosting.json` with its assigned `project_id`, `capabilities: ["mcp"]`, `r2: "BUCKET"`, and `d1: null`. Run `node --test` and `node build.mjs`, push that tested source to the private Site and publish the matching build. Keep the previous Site version and successful Azure release ID privately.
5. For initial activation, enable `Planning__Enabled` on the API. Verify an anonymous planning request returns 401. Install the private plugin, link the Microsoft owner account and verify an explicitly chosen reversible change appears once under the owner in dashboard history. Test an alternate account, a stale ETag, repeat URL intake and a per-talk outcome. Complete the [private inventory preview, recovery rehearsal and reviewed import](../tools/SpeakerPipeline.Migrate/README.md) before switching the project to the live inventory.
6. In a fresh ordinary chat and a fresh project chat, select Speaker Pipeline and verify an open-CFP lookup and a backlog change. Exercise keyboard input, dictation and Voice Live, including on-screen approval when requested. Then add the following to the Conference Planning project instructions.

> Use Speaker Pipeline for current speaking opportunities, board status and recorded submissions. Show the organizer source and deadline precision when discussing open CFPs. Save my explicit backlog decisions there. Ask me which edition or talk I mean when a match is ambiguous. Record a submission only after I confirm the talk and its actual details.

For a navigation update to an active deployment, verify both links, the signed-out dashboard, owner session, private Site connection, and a read in ChatGPT. Exercise writes against synthetic pipeline data. Record the successful Azure CI run and published Site version. To roll back this UI update, restore the previous tested packages and private Site version.

If rolling back the initial activation of the planning API itself, disable `Planning__Enabled` to stop planning access, then redeploy the previous private Site version and prior successful Azure packages as needed. Keep the stored inventory and command histories. Recover reviewed import operations through their separate data-recovery procedure. Monitor API response status, discovery outcomes and authenticated smoke checks without logging tokens, source URLs or personal notes.

Record the Site client credential's expiry privately. Before it expires, create a replacement on the same client, update the Site secret, deploy the new environment revision and verify owner access. Revoke the superseded credential after verification.
