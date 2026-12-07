# Compatibility tests: published clients against this server

The backend is updated before the clients: apps from the App Store and Play Store run an older
SignalARRR client for a long time. These tests run the **last published** clients against the
`IntegrationTestServer` of this checkout, so a server change that breaks them fails CI.

| Folder | Client under test | Pinned in |
|---|---|---|
| `dotnet/` | NuGet `Cocoar.SignalARRR.Client` 6.0.0-beta.2 (with its source generator), net10.0 and net11.0 | `Directory.Packages.props`, `dotnet/packages.lock.json` |
| `typescript/` | npm `@cocoar/signalarrr` 6.0.0-beta.2 | `typescript/package.json`, `typescript/package-lock.json` |

Nothing here references the projects of the checkout. `Directory.Build.props`, `Directory.Build.targets`
and `Directory.Packages.props` stop MSBuild from importing the repository's own files, `nuget.config`
and `typescript/.npmrc` allow only the public feeds, and both lock files fix every transitive package.
The client-side contracts (`dotnet/Contracts.cs`, the handler names in the TypeScript test) are
written as an app on the published client writes them; their wire names must equal the server's.

## What is covered

Server-to-client calls: a void call, a call with a result, a list result, a stream (.NET), a
cancellation reaching the client's token (.NET), and a method the server marks `[Durable]`
(`TestShared.IDurableTestClient.Echo` through `/__test/trigger-durable-legacy`). A released client
announces no durable-call capability, so the server must make that call bound to the connection,
as before, and the client handler must run exactly once.

## Running

```sh
scripts/run-integration-tests.sh compat                            # server on net10.0
DOTNET_TARGET_FRAMEWORK=net11.0 scripts/run-integration-tests.sh compat
```

`scripts/run-integration-tests.sh` without an argument runs them too, which is how the CI job
`integration-test` runs them on pull requests and on `develop`.

## Raising the pinned version

The pin follows the latest published 6.0.x client (no stable 6.0 exists yet, hence the beta). When a
newer one is published, change the version in `Directory.Packages.props` and
`typescript/package.json`, then refresh the lock files (npm 10 fails to resolve vitest's peers
here, npm 11 does not; `npm ci` of npm 10 reads the result):

```sh
dotnet restore src/tests/compat/dotnet --force-evaluate
(cd src/tests/compat/typescript && npx npm@11 install --ignore-scripts)
```
