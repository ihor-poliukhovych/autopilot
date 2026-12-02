# Secrets and the hosts they may go to

A secret goes only to its own host. The check is in code (`OutboundHostGuard`, `src/Autopilot.Core/Net`): the host of
the target address is compared with the allowed host before the request is built; on a mismatch the request is refused
and nothing is sent. A redirect is never followed: a 3xx answer is an error, so the secret is not sent again.

| Secret | Where it is read | Hosts it may go to | Redirects | Status |
|---|---|---|---|---|
| Azure DevOps token (PAT or Entra bearer), and the git extra header (`ToGitExtraHeader`) | `AzureDevOpsClient`, `AzureDevOpsCredential` | only the host of the project setting `organizationUrl` (https, normally `dev.azure.com`) | not followed (the client's HttpClient has automatic redirects off, a 3xx answer is an error; git runs with `http.followRedirects=false`) | checked |
| Azure DevOps service principal client secret (`AUTOPILOT_ADO_CLIENT_SECRET`, with the tenant and client id variables) | environment variable | only `login.microsoftonline.com`; the Entra token it returns goes only to the `organizationUrl` host | not followed | check added in a later slice |
| GitHub token (variable named in the GitHub tool settings) | `GitHubToolConnector`, read at each call | only `api.github.com`, or the host of the `HttpClient` base address when one is set | not followed | checked |
| Notification webhook address (`notifications.webhook.url`; the address is itself a secret) | project settings | only its own configured host | not followed | check added in a later slice |

Tests: `GitHubToolConnectorTests` (another host refused with no request sent; a 302 to another host not followed);
`AzureDevOpsClientTests` (`A_request_to_another_host_is_refused_and_nothing_is_sent`, `A_redirect_to_another_host_is_not_followed`);
`GitPusherTests` (`A_remote_on_another_host_is_refused_and_nothing_is_pushed`).
