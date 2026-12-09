# Gemini consumer-Web login and readiness probe

This runbook uses the Gemini consumer website through a dedicated persistent
browser Profile and an authorized overseas egress. It does not use a Gemini API
key and never places a password, Cookie, authorization header, proxy credential,
or full answer in Collector configuration or logs.

## 1. Open and review the authorized page

Use a dedicated profile. Complete Google login and any verification manually;
the Collector does not read credentials, automate challenges, or bypass access
controls.

```bash
export COLLECTOR_PROFILE_DIRECTORY=/absolute/path/aivc/real-smoke/gemini-overseas
export COLLECTOR_SUPPORTED_PLATFORMS=gemini
pnpm collector:login
```

If login requires a normal user-managed Chrome session, start a dedicated
Chrome profile with a local-only CDP endpoint, log in visibly, then set:

```bash
export COLLECTOR_BROWSER_CDP_URL=http://127.0.0.1:9222
```

Review only non-secret DOM markers for authenticated state, new conversation,
composer, submit control, active conversation, assistant answer, generation,
completion, and answer-associated citations. Store the selectors outside Git:

```json
{
  "version": 2,
  "origin": "https://gemini.google.com",
  "samplingMode": "default_conversation",
  "reviewedAt": "<ISO timestamp>",
  "verifiedOnAuthorizedPage": true,
  "selectors": { "<each selector key>": "<reviewed selector>" }
}
```

No bundled selector is treated as live evidence. A review does not expire with
time; contracts fail closed when their origin or sampling mode changes. Default
conversation mode does not prove that Gemini used Google Search grounding.

## 2. Check readiness

```bash
export GEMINI_PAGE_CONTRACT_PATH=/absolute/path/aivc/real-smoke/gemini-page-contract.json
pnpm collector:probe
```

A `ready` result confirms the reviewed page is ready in that profile. Verify overseas
egress independently. The configured country is an operator assertion.

Keep the Gemini matrix disabled. The native collector supports login and probe for
Gemini, but its real-task approval guard rejects a leased Gemini task with
`task_not_approved` before sending a question.
