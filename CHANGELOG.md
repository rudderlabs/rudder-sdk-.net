#

## [2.0.5](https://github.com/rudderlabs/rudder-sdk-.net/compare/v2.0.4...v2.0.5) (2026-12-23)


### Miscellaneous

* **ci:** stop persisting checkout credentials ([#74](https://github.com/rudderlabs/rudder-sdk-.net/issues/74)) ([92f06a8](https://github.com/rudderlabs/rudder-sdk-.net/commit/92f06a85ab4eccf199f614ca488dbc735509fac3))
* enforce 80% line coverage for the net5.0 tests ([#71](https://github.com/rudderlabs/rudder-sdk-.net/issues/71)) ([86f4191](https://github.com/rudderlabs/rudder-sdk-.net/commit/86f41917b1e612dc4d05765193054dabb4cf9522))
* sdk-7751 add loopback http integration tests ([#72](https://github.com/rudderlabs/rudder-sdk-.net/issues/72)) ([ccba0fc](https://github.com/rudderlabs/rudder-sdk-.net/commit/ccba0fc3debd691cb6a3540709e14b4b17c9449a))
* validate sample app builds in ci ([#69](https://github.com/rudderlabs/rudder-sdk-.net/issues/69)) ([b3c4ee6](https://github.com/rudderlabs/rudder-sdk-.net/commit/b3c4ee6291da58a86a1e83e1e90782bd0a7460cc))

## [2.0.4](https://github.com/rudderlabs/rudder-sdk-.net/compare/v2.0.3...v2.0.4) (2026-12-03)


### Bug Fixes

* report oversized event failures ([#62](https://github.com/rudderlabs/rudder-sdk-.net/issues/62)) ([9b26f0d](https://github.com/rudderlabs/rudder-sdk-.net/commit/9b26f0dd6e495e4d965b3243b82820f5afdde2b2))


### Miscellaneous

* allow for nuget indexing delays ([#51](https://github.com/rudderlabs/rudder-sdk-.net/issues/51)) ([ba70edc](https://github.com/rudderlabs/rudder-sdk-.net/commit/ba70edc0ed4b2d3135faef1948016dd81300008e))
* apply security-first dependabot policy ([#53](https://github.com/rudderlabs/rudder-sdk-.net/issues/53)) ([1906d2f](https://github.com/rudderlabs/rudder-sdk-.net/commit/1906d2f443f86adf5f86ed27c681aa392175816d))
* **deps:** pin regex package in netstandard20 tests ([f4bd305](https://github.com/rudderlabs/rudder-sdk-.net/commit/f4bd305990d8f856a7b89b8c31efec9ea7ec9c42))
* move the PR title check to check-pr-title v2.0.3 ([#54](https://github.com/rudderlabs/rudder-sdk-.net/issues/54)) ([5cec5c1](https://github.com/rudderlabs/rudder-sdk-.net/commit/5cec5c16cff4d1221f0ce043e9c0d270644af976))
* sdk-5986 run full live e2e on release prs ([#59](https://github.com/rudderlabs/rudder-sdk-.net/issues/59)) ([ccd882b](https://github.com/rudderlabs/rudder-sdk-.net/commit/ccd882b83954fac9ad6440bb03f4f9de876b7503))
* sdk-7179 import dotnet test coverage into sonarcloud ([#63](https://github.com/rudderlabs/rudder-sdk-.net/issues/63)) ([796da72](https://github.com/rudderlabs/rudder-sdk-.net/commit/796da72c7b0aed6ecc393a8b23310ac12230a6ed))
* sdk-7217 update e2e action pin ([#61](https://github.com/rudderlabs/rudder-sdk-.net/issues/61)) ([194497f](https://github.com/rudderlabs/rudder-sdk-.net/commit/194497f993ea27a84407a63159709bb9eb493d48))
* validate the exact published nuget package ([#55](https://github.com/rudderlabs/rudder-sdk-.net/issues/55)) ([548aba6](https://github.com/rudderlabs/rudder-sdk-.net/commit/548aba67641dd2cf59c78414af770cbe522e9a00))
* verify published e2e with per-run cleanup ([#57](https://github.com/rudderlabs/rudder-sdk-.net/issues/57)) ([99d19c4](https://github.com/rudderlabs/rudder-sdk-.net/commit/99d19c4075e0412e58138ccaad2d8c5b687edbb1))


### Documentation

* add a readme to the nuget package ([#64](https://github.com/rudderlabs/rudder-sdk-.net/issues/64)) ([b3436b3](https://github.com/rudderlabs/rudder-sdk-.net/commit/b3436b3b3ece57c910df516df67088e691a776ee))

## [2.0.3](https://github.com/rudderlabs/rudder-sdk-.net/compare/v2.0.2...v2.0.3) (2026-09-25)


### Bug Fixes

* sdk-5270 resolve nuget package path before publishing ([#48](https://github.com/rudderlabs/rudder-sdk-.net/issues/48)) ([ef1b5a2](https://github.com/rudderlabs/rudder-sdk-.net/commit/ef1b5a271bd211af9f84ce793848071f5e542428))


### Miscellaneous

* add Dependabot version-update config (SEC-359) ([#40](https://github.com/rudderlabs/rudder-sdk-.net/issues/40)) ([e7338b0](https://github.com/rudderlabs/rudder-sdk-.net/commit/e7338b029f1efb2461562e732900f03f28edbd5e))
* analyze master after merges ([#49](https://github.com/rudderlabs/rudder-sdk-.net/issues/49)) ([aa5ec3f](https://github.com/rudderlabs/rudder-sdk-.net/commit/aa5ec3f5018a38e30d18ceeb96163ab946f67170))
* migrate nuget publish to trusted publishing ([#33](https://github.com/rudderlabs/rudder-sdk-.net/issues/33)) ([bac8dc1](https://github.com/rudderlabs/rudder-sdk-.net/commit/bac8dc179c4ebd1a3f76a52d82932e415a9e4f90))
* sdk-5335 notify slack of github releases ([#41](https://github.com/rudderlabs/rudder-sdk-.net/issues/41)) ([65f7a92](https://github.com/rudderlabs/rudder-sdk-.net/commit/65f7a922025e44a90a83b6883499c8a68ba9cbc8))
* sdk-5339 decommission stale develop branch ([#43](https://github.com/rudderlabs/rudder-sdk-.net/issues/43)) ([2943fe4](https://github.com/rudderlabs/rudder-sdk-.net/commit/2943fe46388159d2a30516e17104d4d99573127c))
* switch branding images to CDN URLs ([#46](https://github.com/rudderlabs/rudder-sdk-.net/issues/46)) ([9389cbd](https://github.com/rudderlabs/rudder-sdk-.net/commit/9389cbdc0155ee31f6f9ed3f2a13cdd9a29fa44c))
* update branding icon and readme images ([#44](https://github.com/rudderlabs/rudder-sdk-.net/issues/44)) ([e0cd057](https://github.com/rudderlabs/rudder-sdk-.net/commit/e0cd0577d20d7971c33310328e08198ff17f7e7c))
* verify nuget publication before release notification ([#50](https://github.com/rudderlabs/rudder-sdk-.net/issues/50)) ([eababac](https://github.com/rudderlabs/rudder-sdk-.net/commit/eababac6f1c227dda62f09e80334fc894d4c12a5))


### Documentation

* sdk-5270 document the complete nuget release process ([#47](https://github.com/rudderlabs/rudder-sdk-.net/issues/47)) ([0f26c0b](https://github.com/rudderlabs/rudder-sdk-.net/commit/0f26c0b2a3b1498a17af3579cb7f1f9c98a5d931))

## [2.0.2](https://github.com/rudderlabs/rudder-sdk-.net/compare/v2.0.1...v2.0.2) (2026-07-20)


### Miscellaneous

* **codeowners:** set sdk_team as code owners ([#38](https://github.com/rudderlabs/rudder-sdk-.net/issues/38)) ([e430265](https://github.com/rudderlabs/rudder-sdk-.net/commit/e430265f5af5e0bf2f6343875b87bd838ba6bfd1))
* remove notion pr sync workflow ([61a0c0d](https://github.com/rudderlabs/rudder-sdk-.net/commit/61a0c0d1cbba2166d8b37936109ba779737b6ff5))
* remove notion pr sync workflow ([67bc4c6](https://github.com/rudderlabs/rudder-sdk-.net/commit/67bc4c6ef27b13bb6ea68dffb47dbf7a37f00ec1))
* sdk-4993 migrate dotnet sdk to release-please ([28c25ed](https://github.com/rudderlabs/rudder-sdk-.net/commit/28c25edd2849aaaa40a16781c59f1cb41deab230))
* sdk-4993 migrate dotnet sdk to release-please ([6120660](https://github.com/rudderlabs/rudder-sdk-.net/commit/6120660d0aa35740f4973880687e1ab93273908d))
* sdk-4993 update readme versions with release-please ([878135f](https://github.com/rudderlabs/rudder-sdk-.net/commit/878135faec61a66fc9e4004f5e8435880abb5a6a))

## [2.0.1](https://github.com/rudderlabs/rudder-sdk-.net/releases/tag/v2.0.1) (2026-05-15)

### Bug Fixes

- Resolved Snyk vulnerabilities in SDK dependencies (#28)
- Upgraded OSS dependencies with known vulnerabilities (#17)
- Fixed Snyk security issues in dependencies (#14)

## [2.0.0](https://github.com/rudderlabs/rudder-sdk-.net/releases/tag/v2.0.0) (2023-02-16)

### Breaking Changes

- Enabled the Gzip Compression Support by default

### Features

- Added a property channel, which is set to server in every event to indicate that this event is fired from server side SDK
- Added Support for .Net 5.0

## [1.0.1](https://github.com/rudderlabs/rudder-sdk-.net/releases/tag/v1.0.1) (2021-05-13)


### Bug Fixes

- Fixed the setup related issues
