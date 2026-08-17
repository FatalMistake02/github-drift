# GitHub for Drift

A Drift plugin that show GitHub notifications.

## Features

- Polls GitHub's notification endpoint at the server-provided interval.
- Uses `Last-Modified` conditional requests so unchanged checks do not consume
  the normal REST API rate limit.
- Encrypts the GitHub token for the current Windows user with DPAPI.
- Opens the issue, pull request, commit, discussion, or release when clicked.
- Optionally marks the GitHub notification thread read when clicked.
- Loads all repositories visible to the token and supplies searchable owner,
  repository, reason, and subject-type suggestions to Drift rules.
- Supports either Send-by-default or Block-by-default rule behavior.

## Connect GitHub

GitHub's notification API accepts only a classic personal access token. GitHub
App tokens and fine-grained personal access tokens do not work with this API.

1. Create a [classic personal access token](https://github.com/settings/tokens/new?scopes=notifications&description=Drift).
2. Give it the `notifications` scope.
3. Add the `repo` scope if private repositories should be available to the
   plugin and its rule suggestions.
4. Install `GitHub.zip` from Drift's **Plugins** page.
5. Open **GitHub** in Drift's sidebar and paste the token.

The settings page saves changes automatically. The token is encrypted for the
current Windows account and is not written to the plugin's `settings.json`.
Use **Disconnect GitHub** on the settings page to remove it from the computer.

## Settings

- **Enable GitHub notifications** starts or stops inbox checks.
- **Mark read when opened** controls whether opening a Drift notification also
  marks its GitHub thread read.
- **Notify existing inbox items after reconnecting** sends the unread items
  already in the inbox when the plugin starts with fresh state. A large inbox
  can briefly make Drift lag while those notifications are created.
- **Default action** either sends notifications unless a Block rule matches or
  blocks them until a Send rule matches.
- **Notification priorities** configures pull requests, issues, commits,
  discussions, releases, workflow failures, other workflow activity, security
  alerts, mentions and requests, and everything else independently.

Mentions, team mentions, review requests, and deployment approval requests use
the **Mentions and requests** priority even when the underlying item is a pull
request or issue.

## Rules

Choose **GitHub** as a rule's origin to match any combination of:

- notification type;
- priority;
- owner or organization;
- repository;
- GitHub notification reason; and
- subject type.

Owner and repository fields include every repository returned for the token
and support typing to filter their suggestions. The catalog refreshes in the
background, so newly available repositories can take a little while to appear. A owner or repository does not have to be in the suggestions to work. You can type in any valid owner or repository.

## License

GitHub for Drift is licensed under the [Mozilla Public License 2.0](LICENSE).
Copyright © 2026 Caleb Roche. The GitHub name and logo are trademarks of GitHub,
Inc.; this project is not affiliated with or endorsed by GitHub.
