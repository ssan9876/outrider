# Making a release

1. Set the version in `Directory.Build.props`, replace "not released yet" with the date in `CHANGELOG.md`, and merge to `main`.
2. When CI is green on `main`: `git tag v0.11.0 && git push origin v0.11.0`
3. The [Release workflow](../.github/workflows/release.yml) runs all tests, builds on GitHub's machines, signs if that is set up, and creates a **draft** release with
   the downloads, checksums and proof of origin.
4. Install from the draft once, on a new machine and as an upgrade. Then publish it.

A published version is never replaced. If something is wrong with it, make a new one.

## Signing
Windows files are signed through [SignPath Foundation](https://signpath.org). The private key stays there. Nobody can sign from their own computer:
SignPath checks that the files come from this repository's workflow, and an approver has to agree to each release.

Signed are only files built from this repository: `beacon-agent.exe` and its two installers, `beacon-server.exe` and `.dll`, `Beacon.Contracts.dll`, and the two PowerShell
scripts. [release.xml](../.signpath/artifact-configurations/release.xml) lists them and refuses files without the product name "Outrider" and the version of the
release. Libraries of other projects keep their own signature or none.

### Setting it up, once SignPath has accepted the project
1. At SignPath, create the project `outrider` with this repository's address, link the trusted build system **GitHub.com**, and paste `release.xml` as its artifact configuration.
2. Create the signing policy `release-signing` with the approvers from the [code signing policy](../README.md#code-signing-policy), and a submitter with an API token.
3. In the repository's settings under **Secrets and variables > Actions**, add the secret `SIGNPATH_API_TOKEN` and the variable `SIGNPATH_ORGANIZATION_ID`. The variables
   `SIGNPATH_PROJECT_SLUG` and `SIGNPATH_POLICY_SLUG` are only needed for other names than above.
4. From the next tag on, the workflow waits up to five hours for the approval at SignPath.

Every committer and approver uses multi-factor authentication for both GitHub and SignPath.
