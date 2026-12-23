# Security policy

## Report a vulnerability

Report a vulnerability privately through GitHub: open the **Security** tab of this repository and choose **Report a vulnerability** ([direct link](https://github.com/ZarK/minnex.photos/security/advisories/new)). Only the maintainer (`@ZarK`) sees the report.

Do not open a public issue, pull request, or discussion for a vulnerability.

Include:

- the version or commit;
- what an attacker can do, and what they need first (for example local access, a crafted file, or network access);
- the steps or a small test case that shows it.

Do not attach personal files, real photos, real messages, or other private data. Make a test case from synthetic or public files instead.

## What to expect

- An answer to the report within 7 days.
- A fix, or a plan with a date, within 30 days for a confirmed vulnerability.
- A GitHub security advisory when the fix is released, with credit if you want it.

## Supported versions

Security fixes go into the newest released version of Minnex Photos. Older versions receive no fixes; update to the newest version.

## Scope

In scope: the Minnex Photos desktop shell, web interface, local engine, import/export pipelines, and paired local-network access in this repository. Examples: modifying or deleting source photo files, bypassing local API or paired-device authentication, leaking hidden or blurred media, writing outside target folders, or sending user data over the network without explicit consent.

Out of scope: other Minnex repositories (which have their own security policies) and issues in third-party bundled tools or libraries that do not affect Minnex Photos (report those upstream).
