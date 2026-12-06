# Changelog

## [3.0.3](https://github.com/gregyjames/LeaderElection/compare/v3.0.2...v3.0.3) (2026-12-06)


### Bug Fixes

* **blob:** invalidate cached BlobClient on authentication or authorization errors ([3f3b02a](https://github.com/gregyjames/LeaderElection/commit/3f3b02a1a4e15fbc901e1a1720258870dd852d65))
* **blob:** reuse BlobClient across retries and lazily create container and blob ([4593b5f](https://github.com/gregyjames/LeaderElection/commit/4593b5f4bb589ccd78e36e24e58c9630494cc71a))
* Bump the nuget-dependencies group with 7 updates ([#113](https://github.com/gregyjames/LeaderElection/issues/113)) ([9371e7e](https://github.com/gregyjames/LeaderElection/commit/9371e7ea41b6ae1ecadebae88e0f39698446e395))
* **core:** wake leader loop and ignore disposed semaphore in OnLeadershipLostAsync ([f57e505](https://github.com/gregyjames/LeaderElection/commit/f57e5051c298e635414d4d5cffed93b2017bfaff))
* **core:** wake leader loop when TryAcquireLeadershipAsync acquires leadership ([bf299e0](https://github.com/gregyjames/LeaderElection/commit/bf299e0eb976773ed8115bc2d5c80022be772e1a))
* **fusion-cache:** register FusionCacheLeaderElection as keyed singleton in DI ([41ecfc3](https://github.com/gregyjames/LeaderElection/commit/41ecfc35067db0a83f89cab8e24d0052c11f1462))
* **postgres:** prevent StateChange disposal crash and stale-connection leadership reset ([d119bf9](https://github.com/gregyjames/LeaderElection/commit/d119bf91fe7bb532d4241792d2179c4381bce5f4))

## [3.0.2](https://github.com/gregyjames/LeaderElection/compare/v3.0.1...v3.0.2) (2026-12-06)


### Bug Fixes

* pass CONFIGURATION to dotnet run in example tasks ([a7c2a43](https://github.com/gregyjames/LeaderElection/commit/a7c2a43a9ad55e5e9a6113cfddce18cf4778f6c5))
* quote pkg_target in Taskfile push task ([dd8f76b](https://github.com/gregyjames/LeaderElection/commit/dd8f76bf7f799c29eb1d77f549a6bfa02a633fe6))
* quote TARGET in Taskfile format tasks ([0c754e8](https://github.com/gregyjames/LeaderElection/commit/0c754e8065a7f13ab7324bdb4e45ba11ab417556))
* split comma-separated REPORT_TYPES in coverage task ([066c999](https://github.com/gregyjames/LeaderElection/commit/066c999eae9afc51be7a6288dfc15f4c876eb6dd))
