# Security policy

## Which versions get fixes

| Version | Security fixes |
|---|---|
| Newest release | Yes |
| Older releases | No, please update |

## Report a security problem

Please do not write about it in a public issue. Report it privately:

1. Open the **Security** tab of this repository.
2. Press **Report a vulnerability**.
3. Say which version you use, what you did, what happened, and what somebody could do with it. Small steps to repeat it help most.

Leave out private things such as passwords, keys and personal file names.

This is a hobby project, so there is no fixed answer time. Reports about lost or damaged files, or about somebody getting access
they should not have, come first. Please give time for a fix before you write about it in public. You get credit if you want it.

## What counts

- A file that is deleted, overwritten or damaged when DubDeck says it is fine
- Writing outside the chosen destination
- A web page or another computer that can control DubDeck without permission
- Getting more rights on the PC through DubDeck

A Windows warning about the installer is not a security problem: the installer is not signed yet. Get DubDeck only from the
[Microsoft Store](https://apps.microsoft.com/detail/9PGV7SPRTKT6) or the **Releases** page here. For the installer, compare its SHA-256 with the one in the release notes.

## Good to know

- DubDeck has no account and no tracking.
- The Windows app does not open a network port. The web server is a separate program, and in the documented setup it listens only
  on the PC itself. Started by hand it trusts everybody who is signed in on that PC, unless you add `--require-key`. As a Windows
  service it always asks for the key. If you open it to a network, callers need the API key from Settings. The connection is not encrypted unless
  you add HTTPS yourself, so do not put it on the internet. Behind a proxy or a port forward, always use `--require-key`.
- Every change on GitHub is scanned for leaked secrets, packages with known holes and risky code. The tools are pinned by SHA-256.
- DubDeck copies with the rights of the person who starts it. Start it as administrator only for a job that needs it: other
  programs of the same person can change its job list, so it then asks before a waiting job starts by itself. It also
  refuses links inside the source and destination.
- Do not run the portable version as administrator from a stick or folder that others can write to.
