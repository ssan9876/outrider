# Contributing

Ideas, bug reports and pull requests are welcome. For anything larger than a small fix, please open an issue first. Security problems go to
[SECURITY.md](SECURITY.md) instead.

## Pull requests
- Every change by someone who is not a committer is reviewed by a committer before it is merged. CI must pass.
- Add a test for what you change. The tests run a real server, database and Linux agent.
- Keep to the style around your change: short, plain comments that say why, and messages that tell people what to do next.
- New dependencies need a reason and an [OSI-approved](https://opensource.org/licenses) license. Add them to `THIRD-PARTY-NOTICES.md`.
- You agree that your contribution is under the [MIT license](LICENSE).

## Build and test
See [Build](README.md#build) and [Development](README.md#development). [CI](.github/workflows/ci.yml) shows the complete setup on a clean Ubuntu, including
the test domain. `tests/install` installs, upgrades, breaks and removes a real server; run it only on a throwaway machine.

How releases are made: [docs/releasing.md](docs/releasing.md).
