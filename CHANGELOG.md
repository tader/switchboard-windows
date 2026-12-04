# Changelog

## [0.6.3](https://github.com/tader/switchboard-windows/compare/v0.6.2...v0.6.3) (2026-12-04)


### Bug Fixes

* credit MacRemote in Public Sharing settings ([31f2dfe](https://github.com/tader/switchboard-windows/commit/31f2dfe231feedef93891cfc366a8d5ad6f27d27))

## [0.6.2](https://github.com/tader/switchboard-windows/compare/v0.6.1...v0.6.2) (2026-12-04)


### Bug Fixes

* retain keyboard focus in Windows Public Sharing ([0fac358](https://github.com/tader/switchboard-windows/commit/0fac3580317823cab5d99ed9eeb28190a2e0f587))

## [0.6.1](https://github.com/tader/switchboard-windows/compare/v0.6.0...v0.6.1) (2026-12-03)


### Bug Fixes

* wait for Cloudflare DNS before verifying public links ([#22](https://github.com/tader/switchboard-windows/issues/22)) ([c4f1b0c](https://github.com/tader/switchboard-windows/commit/c4f1b0cb099504d8384cc3a96ccb478eab14f234))

## [0.6.0](https://github.com/tader/switchboard-windows/compare/v0.5.0...v0.6.0) (2026-12-02)


### Features

* gate Windows public sharing behind experimental opt-in ([d1a9d68](https://github.com/tader/switchboard-windows/commit/d1a9d68fb3462eb57644af6153a0cdb36c2710fb))

## [0.5.0](https://github.com/tader/switchboard-windows/compare/v0.4.3...v0.5.0) (2026-12-01)


### Features

* add Cloudflare sharing on Windows (TDR-65) ([#17](https://github.com/tader/switchboard-windows/issues/17)) ([4f8f76e](https://github.com/tader/switchboard-windows/commit/4f8f76e35b7616e4ed5c100fa5ab9560e22cca55))

## [0.4.3](https://github.com/tader/switchboard-windows/compare/v0.4.2...v0.4.3) (2026-12-01)


### Bug Fixes

* reclaim Windows app update transfers ([d148569](https://github.com/tader/switchboard-windows/commit/d14856904577d797080c19ff1e42708b91fceb87))
* reclaim Windows app update transfers ([ed0dccd](https://github.com/tader/switchboard-windows/commit/ed0dccd504b2759e68f4f0df9a5bac865e216b7e))
* verify the cached update package and preserve legacy transfers ([0780141](https://github.com/tader/switchboard-windows/commit/0780141fc93147e63f58a65839d546c3ce54fd00))

## [0.4.2](https://github.com/tader/switchboard-windows/compare/v0.4.1...v0.4.2) (2026-11-30)


### Bug Fixes

* confirm Windows runtime before pruning rollback artifacts ([f4d6248](https://github.com/tader/switchboard-windows/commit/f4d6248efbacde76cd664646d7e70bfa9ca90522))
* fence Windows install replay with a durable controller baseline ([30de5d5](https://github.com/tader/switchboard-windows/commit/30de5d504989e88e8c2efadafd2a9e9f7faa08c5))
* finalize Windows rollback only under an owned controller lease ([044b884](https://github.com/tader/switchboard-windows/commit/044b884c87e3c2edd7df7f77a951c58d6223c7df))
* preserve private data folder permissions during recovery ([f22b17b](https://github.com/tader/switchboard-windows/commit/f22b17be03ab793797cf4ca9d6c9b6fc95873733))
* prune obsolete Windows runtime artifacts ([09a43cc](https://github.com/tader/switchboard-windows/commit/09a43cc2b2b8940450eb8e918e09e415508e9b1a))
* release Windows updater retention and rollback ([#14](https://github.com/tader/switchboard-windows/issues/14)) ([94c61a9](https://github.com/tader/switchboard-windows/commit/94c61a9dff6e4a1eb96a712d3f3cd070ebc8d0f6))
* retain Windows rollback through the serving startup ([6e67dd3](https://github.com/tader/switchboard-windows/commit/6e67dd3d9f4c9ff015ffff5a0444bee14564dc46))
* wait for the legacy supervisor to release its lease ([ff3f4f1](https://github.com/tader/switchboard-windows/commit/ff3f4f1299be889863d9a8f8525c5c2ce6ff801c))

## [0.4.1](https://github.com/tader/switchboard-windows/compare/v0.4.0...v0.4.1) (2026-11-27)


### Bug Fixes

* start updated servers and restore Activity previews on Windows ([9aa3c12](https://github.com/tader/switchboard-windows/commit/9aa3c12e3594910e61e15f81f2fe9100b2fcb6f4))

## [0.4.0](https://github.com/tader/switchboard-windows/compare/v0.3.0...v0.4.0) (2026-11-26)


### Features

* refine Windows Settings and tray connection sign-in ([1aedad9](https://github.com/tader/switchboard-windows/commit/1aedad9850f7d7be7caebe509899d8fc703e54c6))

## [0.3.0](https://github.com/tader/switchboard-windows/compare/v0.2.0...v0.3.0) (2026-11-25)


### Features

* add secure GitHub token for release requests ([e16f619](https://github.com/tader/switchboard-windows/commit/e16f6196add6b9d15750483a3a98ef64d4d483b1))
* add secure GitHub token for release requests ([920e25a](https://github.com/tader/switchboard-windows/commit/920e25aea2f48afbf80f2615c17b2e93b4a715d9))
* add secure GitHub token for release requests ([a1a35a3](https://github.com/tader/switchboard-windows/commit/a1a35a313e30b8f61f1b67a8bdb49721befdeb07))

## [0.2.0](https://github.com/tader/switchboard-windows/compare/v0.1.0...v0.2.0) (2026-11-25)


### Features

* activate the existing tray app on repeated Windows launches ([a97d1f4](https://github.com/tader/switchboard-windows/commit/a97d1f4e508eddf96e1f34ca822720775157a794))
* add Windows maintenance, signed release automation and UI smoke coverage ([a1a18b9](https://github.com/tader/switchboard-windows/commit/a1a18b9989cbfc271a12170e4b11be51540d2413))
* add Windows tray manager ([79cd0de](https://github.com/tader/switchboard-windows/commit/79cd0ded0cebdd7550403bfc706b670df559a19f))
* add Windows tray manager implementation ([abe0c02](https://github.com/tader/switchboard-windows/commit/abe0c02b41adaf8c6380096b54f6c1f995f2936c))
* complete pinned release browsing and runtime identity checks ([da9949c](https://github.com/tader/switchboard-windows/commit/da9949c9493dda5fcb5b124d4cdc5b1c556d1364))
* finish Windows lifecycle controls and document signed release setup ([1adbbe2](https://github.com/tader/switchboard-windows/commit/1adbbe2295d9b60b736598307ab49a866157b77a))
* reflect managed server versions and expose queued update cancellation ([ef7c967](https://github.com/tader/switchboard-windows/commit/ef7c967febdd91d25f3a3a2057eadcb83ef463b2))
* verify signed app update feeds before installation ([4cdf4ba](https://github.com/tader/switchboard-windows/commit/4cdf4ba59c5f57d9169d9ab02b083e39c6958357))


### Bug Fixes

* bound Windows ownership checks and disable development app updates ([a949ecd](https://github.com/tader/switchboard-windows/commit/a949ecdd9d91adbb7f53b04310c10022977e9b79))
* grant the signed release job its required OIDC permission ([5a3abdf](https://github.com/tader/switchboard-windows/commit/5a3abdf2eeed227587c1f59016cc379b88c233cb))
* handle transient Windows file locks during private staging cleanup ([d156352](https://github.com/tader/switchboard-windows/commit/d15635223ff24cfc7a1d520b2ea9e479e1834739))
* persist runtime selection durably and validate folder boundaries ([130b2a9](https://github.com/tader/switchboard-windows/commit/130b2a9db0062de48cc0c44bfe6b0dedee70ccac))
* preserve settings focus during status polling and system theme changes ([df1da0a](https://github.com/tader/switchboard-windows/commit/df1da0aecfaa38cdce33e2883677a787b25c09d2))
* reap owned descendants after unexpected supervisor exit ([bd3b354](https://github.com/tader/switchboard-windows/commit/bd3b35403e0cafb08570dcc06f3d8b2d82f3cd6e))
* refresh activated settings and expose Windows startup approval controls ([5d0dbfb](https://github.com/tader/switchboard-windows/commit/5d0dbfb3ccdbd5857ec2d984c95d5a50e8e205cb))
* render explicit accessible surfaces in Windows light and dark modes ([32275a7](https://github.com/tader/switchboard-windows/commit/32275a71346574877ee52dad9b0bb989768c3d78))
* require queued server updates to be resolved before runtime selection ([6d78a0a](https://github.com/tader/switchboard-windows/commit/6d78a0a729cf3f61dbc41e4ea3df36b679953baf))
* require Windows verification inside the password recovery command path ([506ea54](https://github.com/tader/switchboard-windows/commit/506ea540a97b34b73520b82f5bdd1e0478c90bfc))
* show both Windows app and server update panels with regression coverage ([a52a668](https://github.com/tader/switchboard-windows/commit/a52a66879615cbcf24cccd480b74df10f9a2dcdc))
* verify backups with durable streaming copies and create the log folder on demand ([1b21dbc](https://github.com/tader/switchboard-windows/commit/1b21dbc439107d0fe409956cffddfe8062cde521))
* verify Windows update signatures and bound installation cancellation ([35c19bc](https://github.com/tader/switchboard-windows/commit/35c19bc642a94c85ba0e4ae41eab09ea49b930a0))
