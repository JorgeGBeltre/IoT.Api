# IoT.Api — Unified Multi-Tenant IoT Platform Backend, Embedded MQTT 5.0 Broker & Multi-Protocol Ingestion Engine

**Cloud-Native .NET 8 Clean Architecture Backend with Embedded Multi-Tenant MQTT 3.1.1 / 5.0 Broker, Binary/ASCII GPS TCP Gateway, Secure Chunked OTA Engine, PostgreSQL 16 + PostGIS 3.4 Row-Level Security, Redis 7, and Real-Time SignalR Streaming**

[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
[![C# 12](https://img.shields.io/badge/C%23-12-239120)](https://learn.microsoft.com/en-us/dotnet/csharp/)
[![MQTT 5.0](https://img.shields.io/badge/MQTT-5.0%20%7C%203.1.1-orange)](https://mqtt.org)
[![Database](https://img.shields.io/badge/PostgreSQL%2016-PostGIS%203.4%20%2B%20RLS-336791)](https://postgis.net/)
[![Cache](https://img.shields.io/badge/Redis-7.4-DC382D)](https://redis.io/)
[![Realtime](https://img.shields.io/badge/Realtime-SignalR-00A4EF)](https://learn.microsoft.com/en-us/aspnet/core/signalr/introduction)
[![Architecture](https://img.shields.io/badge/Architecture-Clean%20Architecture-purple)](#architecture)
[![Docker](https://img.shields.io/badge/Docker-Compose%20Ready-2496ED)](#production-deployment-with-docker-compose)

---

**IoT.Api** is the unified multi-tenant backend, embedded message broker, multi-protocol ingestion engine, and Over-The-Air (OTA) firmware distribution server of the **VESIS IoT Platform**. Engineered in **.NET 8 (C# 12)** following strict **Clean Architecture (Hexagonal / Onion Architecture)** principles with **CQRS (MediatR)**, the backend isolates pure domain entities and business invariants from persistence, transport protocols, and API controllers.

Together with the **[IoT.Front](https://github.com/JorgeGBeltre/IoT.Front)** web administration console and the **[IoT.App](https://github.com/JorgeGBeltre/IoT.App)** cross-platform Flutter mobile application, **IoT.Api** provides a complete end-to-end commercial platform capable of onboarding, authenticating, monitoring, controlling, and updating smart switches, industrial LPG tank telemetry nodes, vehicular transit validators, custom ESP32/ESP8266 GPS trackers, and commercial cellular GPS hardware out of the box—without requiring an external MQTT broker.

---

## Table of Contents

- [Platform Ecosystem](#platform-ecosystem)
- [Features](#features)
- [Compatible Devices, Firmware & Protocol Profiles](#compatible-devices-firmware--protocol-profiles)
  - [Native Open-Source Firmware & Embedded SDKs](#native-open-source-firmware--embedded-sdks)
  - [Commercial Cellular GPS & Telematics Trackers](#commercial-cellular-gps--telematics-trackers)
- [Architecture](#architecture)
  - [System Topology](#system-topology)
  - [Layer Separation](#layer-separation)
  - [Directory Tree](#directory-tree)
- [Step-by-Step Device Onboarding, Provisioning & Claiming Lifecycle](#step-by-step-device-onboarding-provisioning--claiming-lifecycle)
- [Embedded Multi-Tenant MQTT 3.1.1 / 5.0 Broker & Topic ACLs](#embedded-multi-tenant-mqtt-311--50-broker--topic-acls)
  - [Broker Authentication & Session Revalidation](#broker-authentication--session-revalidation)
  - [Device-Scoped Topic Topology](#device-scoped-topic-topology)
  - [Cryptographic Account Unlinking (`unlink_proof`)](#cryptographic-account-unlinking-unlink_proof)
- [Multi-Protocol TCP Gateway & HTTP Ingestion](#multi-protocol-tcp-gateway--http-ingestion)
  - [Binary & ASCII TCP Listener Matrix](#binary--ascii-tcp-listener-matrix)
  - [HTTP Telemetry & Attribute Ingestion (`X-Device-Key`)](#http-telemetry--attribute-ingestion-x-device-key)
- [Secure Over-The-Air (OTA) Firmware Updates](#secure-over-the-air-ota-firmware-updates)
- [REST API & Real-Time SignalR Fleet Hub](#rest-api--real-time-signalr-fleet-hub)
  - [REST Controller Overview](#rest-controller-overview)
  - [SignalR Real-Time Hub (`/hubs/fleet`)](#signalr-real-time-hub-hubsfleet)
- [Step-by-Step Configuration (`.env`)](#step-by-step-configuration-env)
- [Step-by-Step Local Development (`.NET 8 SDK`)](#step-by-step-local-development-net-8-sdk)
- [Production Deployment with Docker Compose](#production-deployment-with-docker-compose)
- [Automated Testing & Architecture Verification](#automated-testing--architecture-verification)
- [License](#license)
- [Contact](#contact)
- [Support](#support)

---

## Platform Ecosystem

This repository is the core server component of a unified three-repository IoT platform:

| Component | Repository | Stack | Role |
|---|---|---|---|
| **Backend, Broker & Gateways** | **[IoT.Api](https://github.com/JorgeGBeltre/IoT.Api)** *(this repo)* | .NET 8, PostgreSQL 16 + PostGIS 3.4, Redis 7, MQTTnet 5, SignalR | REST API, JWT/RBAC, PostgreSQL RLS multi-tenancy, embedded MQTT 3.1.1/5.0 broker (`:1883`/`:8883`), multi-port TCP tracker gateway, chunked `HMAC-SHA256` OTA, and real-time SignalR streaming |
| **Web Administration Console** | **[IoT.Front](https://github.com/JorgeGBeltre/IoT.Front)** | React 18, TypeScript, Vite 6, Zustand, Tailwind CSS v4, Mapbox GL / Leaflet | Multi-tenant fleet dashboard, Web Bluetooth / SoftAP / LAN / USB Serial onboarding wizard, tactile multi-channel switch control, live GPS maps & geofences, EKF tank analytics, and OTA campaigns |
| **Cross-Platform Mobile App** | **[IoT.App](https://github.com/JorgeGBeltre/IoT.App)** | Flutter 3, Dart 3 (`Android` / `iOS`) | 2-stage Quick Pairing (`BLE GATT` + `ESP-Touch SmartConfig` + `SoftAP` + `QR/NFC`), `AES-128-CBC` offline-first local LAN (`/zeroconf/*`) control, live SignalR sync, and mobile GPS fleet map |

---

## Features

| Feature | Description |
|---|---|
| **Clean Architecture + CQRS** | Strict dependency inversion across `IoT.Domain`, `IoT.Application` (`MediatR` + `FluentValidation`), `IoT.Infrastructure`, `IoT.Protocols`, `IoT.Api`, and `IoT.Worker`, continuously enforced via `NetArchTest` |
| **Database-Enforced Multi-Tenancy (RLS)** | PostgreSQL 16 Row-Level Security running under a dedicated non-superuser `iot_app` (`NOBYPASSRLS`) role plus hierarchical sub-organization `CustomerPath` tree isolation |
| **Embedded Multi-Tenant MQTT 3.1.1 & 5.0 Broker** | In-process `MQTTnet.Server` (`EmbeddedMqttBroker`) listening on `:1883` (MQTT) and opt-in `:8883` (MQTTS TLS with PFX/PEM certificates and optional `MQTT_DISABLE_PLAINTEXT=true`), eliminating external broker dependencies |
| **Per-Device Credentials & Live Session Revalidation** | Authenticates each device via its own rotatable `ApiKey` (`MQTT 5.0` `UserProperty` `ApiKey` + `ChipId`, or `MQTT 3.1.1` `Username = ApiKey` / `ClientId = ChipId`), revalidates active sessions every `60 s`, and enforces strict per-device topic ACLs (`MqttTopicAcl`) |
| **Multi-Protocol Binary & ASCII TCP Gateway** | Concurrent TCP listeners (`MultiProtocolTcpGatewayService`) decoding `GT06` (`:5023`), `Mictrack` (`:5024`), `Queclink @Track` (`:5027`), `Coban` (`:5013`), `iStartek` (`:5001`), and `Jointech` (`:5002`) binary/ASCII frames with `CRC` verification and protocol ACKs |
| **Declarative Device Profiles & Scriptable Converters** | `ProtocolRegistry` (`IoT.Protocols`) pairs native C# profiles (`RelaySwitchProfile`, `GlpPressureProfile`, `GpsTrackerProfile`, `TicketValidatorProfile`, `R12LFDeviceProfile`) with sandboxed JavaScript (`Jint`) custom payload converters |
| **Unified 2-Stage Provisioning & Claiming** | `POST /api/v1/devices/provision` and `POST /api/v1/devices/claim` issue complete onboarding bundles (`deviceId`, `apiKey`, `mqttHost`, `mqttPort`, `bindToken`, `otaHmacKey`, BLE/SoftAP/LAN/Serial templates) and verify hardware `deviceKey` authenticity |
| **Cryptographic Account Unlinking** | Computes deterministic `unlink_proof = SHA256(deviceKey + ":UNLINK:" + chipId)[0..31]` on device deletion, dispatching `devices/<ChipID>/unlink/command` and rejecting subsequent reconnects with `CONNACK`/`DISCONNECT` `0x87` (`ACCOUNT_UNLINKED:<proof>`) |
| **Deterministic Command Sequencing & LAN Connector** | Monotonic `sequence` ordering, idempotency `commandId` correlation (`devices/<ChipID>/commands/ack`), scheduled UTC timer synchronization, and `AES-128-CBC` + `HMAC-SHA256` local LAN `/zeroconf/*` bridging (`LanZeroconfConnectorService`) |
| **Secure Chunked OTA Engine** | Streams Base64-encoded firmware chunks over `ota/<ChipID>` with MQTT 5.0 `UserProperties` (`firmware_version`, `sha256`, `hmac_sig`, `target_model`), compatible with both **[MQTTOTAv5](https://github.com/JorgeGBeltre/MQTTOTAv5)** and **[MQTTOTA](https://github.com/JorgeGBeltre/MQTTOTA)** |
| **PostGIS Spatial Analytics & Geofencing** | Native `NetTopologySuite` + PostGIS 3.4 spatial indexing, circular/polygon geofence breach detection, stationary coordinate drift filtering, cellular LBS metadata storage, and historical route playback |
| **Real-Time SignalR Streaming** | Pushes tenant-isolated telemetry, relay state transitions, command ACKs, GPS positions, alarms, and OTA progress over `/hubs/fleet` to **[IoT.Front](https://github.com/JorgeGBeltre/IoT.Front)** and **[IoT.App](https://github.com/JorgeGBeltre/IoT.App)** |
| **Hardened Security & Audit Trail** | Short-lived JWT access tokens + rotating refresh tokens, mandatory initial admin password rotation, rate limiting, SSRF host blocking on outbound connectors, persistent DataProtection keys, and immutable security audit logs |
| **Automated Backups, Retention & MCP Server** | Scheduled compressed `pg_dump` container (`iot-postgres-backup`), background telemetry retention worker (`iot-worker`), synthetic fleet load generator (`iot-simulator`), and built-in Model Context Protocol (`McpController`) tooling |

---

## Compatible Devices, Firmware & Protocol Profiles

Any hardware running the open-source firmwares, Arduino/PlatformIO libraries, or commercial telematics protocols below can connect directly to **IoT.Api** and be provisioned, monitored, and controlled from **[IoT.Front](https://github.com/JorgeGBeltre/IoT.Front)** and **[IoT.App](https://github.com/JorgeGBeltre/IoT.App)**.

### Native Open-Source Firmware & Embedded SDKs

| Device / SDK Project | Target Hardware | BLE Code / Profile ID | Transport & Port | Supported Platform Capabilities |
|---|---|---|---|---|
| **[Relay-Wifi (`Relay_Wifi_Esp32`)](https://github.com/JorgeGBeltre/Relay_Wifi_Esp32)** | ESP32 / ESP32-S3 (`1..4` CH Relays) | `0x01` (`relay-switch`) | MQTT 5.0 (`:1883` / `:8883`) + LAN HTTP (`:8081/zeroconf/*`) | BLE GATT (`VESIS-<ID>`) + SmartConfig + SoftAP onboarding, `1..4` channel control, correlated ACKs, `StartupMode`, `Pulse`, 8 UTC timers, cryptographic unlink, and signed OTA |
| **Smart Wi-Fi Power-Metering Switch (`PSC-B67-GL` + VESIS)** | ESP32 / ESP8266 + `CSE7766` | `0x01` (`relay-switch`) | MQTT 5.0 (`:1883` / `:8883`) + LAN HTTP (`:8081/zeroconf/*`) | Relay switching, power-on state, pulse/timers, trimmed-mean `CSE7766` energy telemetry (`V`, `A`, `W`, `kWh`), and local LAN control |
| **[VESIS GPS-ESP32 (`GPS-ESP32`)](https://github.com/JorgeGBeltre/GPS-ESP32)** | ESP32 + SIM7000G LTE-M/NB-IoT + NEO-6M/8M + MPU6050 + Relay | `0x02` (`gps-tracker`) | MQTT 5.0 (`:1883` / `:8883`) | BLE/SoftAP (`GPS-<ID>`) Wi-Fi + cellular APN onboarding, live GNSS + LBS fallback, `STA/LTA` crash/rollover alerts, immobilizer relay actuation, and signed OTA |
| **[GPS Accident Detection System (`GPS`)](https://github.com/JorgeGBeltre/GPS)** | ESP8266 + SIM800L GSM + NEO-6M + MPU6050 | `0x03` (`gps-tracker`) | MQTT 3.1.1 / TLS (`:1883` / `:8883`) | SoftAP (`GPS-ESP8266-<ID>`) onboarding, live GPS + SIM800L LBS fallback, impact/rollover/harsh-driving alerts, remote commands, and `MQTTOTA` updates |
| **[LPG IoT Measurement System (`GLP_Presure`)](https://github.com/JorgeGBeltre/GLP_Presure)** | ESP32-S3 + SIM7600 4G + Ultrasonic + Pt1000 + Pressure + MPU6050 | `0x04` (`glp-pressure`) | MQTT 5.0 (`:1883` / `:8883`) + LAN HTTP (`:8081/zeroconf/*`) | BLE/SoftAP (`GLP-<ID>` / `GLP-CONFIG-<ID>`), 2D Extended Kalman Filter level/temperature fusion, `15 °C` billing liters, autonomy prediction, seismic/tamper guard, and signed OTA |
| **[Toour IoT (`Toour_IoT`)](https://github.com/ProjectToour/Toour_IoT)** | ESP32 + W5500 Ethernet + SIM7670C 4G + PN532 NFC + GNSS | `0x05` (`ticket-validator`) | MQTT 5.0 (`:1883` / `:8883`) | Triple-link failover, BLE/SoftAP (`TOOUR-<ID>`) onboarding with vehicle/driver metadata, NFC/QR transit ticket validation, GNSS + LBS tracking, and signed OTA |
| **Fligo IoT (`FligoV0.0.1`)** | ESP32 + W5500 Ethernet + SIM7670C 4G + NFC/QR + GNSS | `0x06` (`ticket-validator`) | MQTT 5.0 (`:1883` / `:8883`) | Triple-link failover, BLE/SoftAP (`FLIGO-<ID>`) onboarding, transit fare validation, motion/tow/jamming alarms, and signed OTA |
| **Queclink GV50CG Clean Architecture (`GPS_GV50CG`)** | ESP32 / ASR1603 (`@Track v3.03`) | `queclink-gv50cg` | TCP/UDP `@Track` (`:5027`) + BLE (`0xFFF0`) + LAN (`:8081`) | `@Track v3.03` ASCII & binary `HEX` (`CRC-16/XMODEM`) ingestion, virtual ignition, crash/HBM/tow/geofence alarms, and speed-safe immobilizer (`GTDOS`/`GTGDO`) |
| **CalAmp EdgeCore Suite (`LMU_LTE_1041` / `TRGR_212` / `VBU3_116`)** | ESP32 / MDM9207 / CC2652R7 / STM32H7 | `mqtt-v5-json` / Custom | MQTT 3.1.1 / 5.0 (`:1883` / `:8883`) + LAN (`:8081/zeroconf/*`) | `CAVET` CoreMQTT vehicle bus (`J1939`/`OBD-II`/`J1708`) & crash (`dcs`) JSON ingestion via `ProtocolRegistry` / scriptable converters |
| **[ESP32_MQTTv5](https://github.com/JorgeGBeltre/ESP32_MQTTv5)** (`v1.0.10`) | ESP32 / ESP32-S3 Arduino & PlatformIO Library | `mqtt-v5-json` | MQTT 5.0 (`:1883` / `:8883`) | Native MQTT 5.0 client with `UserProperties`, `ReasonString` inspection, `setRawExclusiveTopic`, and bounded packet parsing validated against `EmbeddedMqttBroker` |
| **[MQTTOTAv5](https://github.com/JorgeGBeltre/MQTTOTAv5)** (`v1.0.6`) | ESP32 / ESP32-S3 Arduino & PlatformIO Library | Any MQTT 5.0 Profile | MQTT 5.0 (`ota/<ChipID>`) | Incremental `SHA-256`, `HMAC-SHA256` / `ECDSA` verification, and dual-partition rollback natively driven by `FirmwareOtaService` |
| **[MQTTOTA](https://github.com/JorgeGBeltre/MQTTOTA)** (`v1.2.3`) | ESP32 / ESP8266 Arduino & PlatformIO Library | Any MQTT 3.1.1 / 5.0 Profile | MQTT/MQTTS (`ota/<ChipID>`) | Base64 chunked OTA streaming with `SHA-256` / `HMAC-SHA256` validation for MQTT 3.1.1 and ESP8266/ESP32 deployments |

### Commercial Cellular GPS & Telematics Trackers

Registered natively in `IoT.Protocols/Profiles/ProtocolRegistry.cs` and served by `MultiProtocolTcpGatewayService`:

| Manufacturer | Supported Hardware Models | Profile IDs | Default Gateway Port & Protocol |
|---|---|---|---|
| **Queclink** | `GV50CG`, `GV55`, `GV55W`, `GV300`, `GV300W`, `GL300`, `Garmin-FMI` | `queclink-gv50cg`, `queclink-gv55`, `queclink-gv55w`, `queclink-gv300`, `queclink-gv300w`, `queclink-gl300`, `queclink-garmin-fmi` | TCP `:5027` (`@Track` ASCII `+RESP/+BUFF` & Binary `HEX`) |
| **SEEWORLD** | `R12L-F`, `R11` | `r12l-f`, `seeworld-r12l-f`, `seeworld-r11` | TCP `:5023` (`GT06` Binary `0x7878` / `0x7979`) |
| **Concox** | `GT06N`, `TR06` | `concox-gt06n`, `concox-tr06` | TCP `:5023` (`GT06` Binary) |
| **Benway** | `BW02`, `BW08`, `BW09`, `ET300` | `benway-bw02`, `benway-bw08`, `benway-bw09`, `benway-et300` | TCP `:5023` (`GT06` Binary) |
| **X3Tech** | `NT20` | `x3tech-nt20` | TCP `:5023` (`GT06` Binary) |
| **Mictrack** | `M558G-V2` | `mictrack-m558g-v2` | TCP `:5024` (`GT06` 4G LTE `0x22`/`0x26` Dialect) |
| **Coban** | `TK103`, `TK303G` | `coban-tk103`, `coban-tk303g` | TCP `:5013` (`Coban` ASCII `##,imei:...`) |
| **iStartek** | `VT100`, `VT100-L`, `VT200`, `VT200-L`, `VT900`, `PT60` | `istartek-vt100`, `istartek-vt100-l`, `istartek-vt200`, `istartek-vt200-l`, `istartek-vt900`, `istartek-pt60` | TCP `:5001` (`iStartek` Packet Protocol) |
| **Jointech** | `JT701D` (Electronic Cargo Lock) | `jointech-jt701d` | TCP `:5002` (`JT701` Binary/ASCII Lock & GPS) |

---

## Architecture

### System Topology

```mermaid
flowchart TD
    subgraph Devices["Field IoT Devices & Trackers"]
        ESP["ESP32 / ESP32-S3 / ESP8266 Firmwares\n(Relay-Wifi, GPS-ESP32, GLP_Presure, Toour, Fligo, GPS)"]
        TCP["Commercial GPS Trackers\n(Queclink, SEEWORLD, Concox, Mictrack, Coban, iStartek, Jointech)"]
        HTTPDEV["Webhook & Edge Sensors\n(X-Device-Key HTTP)"]
    end

    subgraph Gateways["IoT.Api — Device-Facing Gateways & Presentation"]
        MQTT["EmbeddedMqttBroker (MQTTnet 3.1.1 / 5.0)\nPorts :1883 (TCP) & :8883 (TLS)"]
        TCPGW["MultiProtocolTcpGatewayService\nPorts :5001, :5002, :5013, :5023, :5024, :5027"]
        REST["ASP.NET Core REST API (/api/v1/*)\n+ HttpIngestionController + McpController"]
        HUB["SignalR FleetHub (/hubs/fleet)"]
    end

    subgraph Core["Clean Architecture Core"]
        PROTO["IoT.Protocols\n(ProtocolRegistry, Profiles, Adapters, Jint Script Engine)"]
        APP["IoT.Application\n(CQRS MediatR Handlers, FluentValidation, Provisioning & OTA Orchestration)"]
        DOM["IoT.Domain\n(Entities: Tenant, Customer, User, Device, Telemetry, Command, GeoPosition)"]
    end

    subgraph Infra["IoT.Infrastructure & Persistence"]
        PG[("PostgreSQL 16 + PostGIS 3.4\n(Enforced Tenant RLS via iot_app)")]
        REDIS[("Redis 7.4\n(Live State, Presence & Rate Limiting)")]
        FS[("Firmware Storage (/app/storage)\n+ DataProtection Keys")]
        WORKER["IoT.Worker (Retention) &\niot-postgres-backup (pg_dump)"]
    end

    subgraph Clients["Unified Operator & End-User Clients"]
        WEB["IoT.Front (React 18 + TypeScript)"]
        MOB["IoT.App (Flutter 3 Mobile)"]
    end

    ESP <-->|"MQTT 5.0 / 3.1.1 + Chunked OTA"| MQTT
    TCP <-->|"Binary / ASCII TCP"| TCPGW
    HTTPDEV -->|"POST /api/v1/ingest/*"| REST

    MQTT --> PROTO
    TCPGW --> PROTO
    PROTO --> APP
    REST --> APP
    APP --> DOM
    APP <--> PG
    APP <--> REDIS
    APP <--> FS
    WORKER --> PG

    APP -->|"Real-Time Events"| HUB
    WEB <-->|"JWT REST + SignalR"| REST
    WEB <--> HUB
    MOB <-->|"JWT REST + SignalR"| REST
    MOB <--> HUB
```

### Layer Separation

1. **`IoT.Domain` (`IoT.Domain/`)**:
   - Pure enterprise core containing aggregate roots and entities (`Tenant`, `Customer`, `User`, `Device`, `DeviceCommand`, `TelemetryRecord`, `GeoPosition`, `Geofence`, `FirmwareRelease`, `SecurityTokens`), value objects, domain events, repository contracts (`IDeviceRepository`, `ISecurityRepositories`), and zero external framework dependencies.
2. **`IoT.Application` (`IoT.Application/`)**:
   - Feature-sliced **CQRS** use cases (`MediatR` commands and queries), `FluentValidation` request validators, multi-tenant authorization guards, 2-stage device provisioning and claiming services (`ProvisionDeviceCommand`, `ClaimDeviceCommand`, `RotateDeviceApiKeyCommand`), deterministic command dispatchers, and OTA rollout coordinators.
3. **`IoT.Protocols` (`IoT.Protocols/`)**:
   - Extensible protocol engine housing `ProtocolRegistry`, declarative `IDeviceProfile` definitions (`RelaySwitchProfile`, `GlpPressureProfile`, `GpsTrackerProfile`, `TicketValidatorProfile`, `R12LFDeviceProfile`, `GenericTrackerProfile`, `ScriptableDeviceProfile`), binary/ASCII protocol adapters (`Gt06ProtocolAdapter`, `QueclinkTrackProtocolAdapter`, `CobanProtocolAdapter`, `IStartekProtocolAdapter`, `JointechProtocolAdapter`, `MqttV5JsonAdapter`), and sandboxed `Jint` custom payload converters.
4. **`IoT.Infrastructure` (`IoT.Infrastructure/`)**:
   - Concrete implementations of persistence and external I/O: EF Core `DbContext` with `NetTopologySuite` PostGIS mappings and automatic session-level PostgreSQL `SET LOCAL app.current_tenant_id` Row-Level Security enforcement, Redis 7 caching, `EmbeddedMqttBroker` (`MQTTnet.Server`), `MultiProtocolTcpGatewayService`, `FirmwareOtaService`, `LanZeroconfConnectorService`, `JwtTokenGenerator`, and `MailKit` SMTP OTP delivery.
5. **`IoT.Api` (`IoT.Api/`)**:
   - ASP.NET Core 8 composition root hosting REST controllers (`/api/v1/*`), OpenAPI/Swagger documentation, JWT + tenant scoping middleware, rate limiting, `FleetHub` (`/hubs/fleet`), and in-process device-facing gateways (`AddDeviceFacingGateways`).
6. **`IoT.Worker` (`IoT.Worker/`)**:
   - Background host executing scheduled data retention, archival cleanup, and health heartbeats (`/tmp/worker-heartbeat`).
7. **`IoT.DeviceSimulator` (`IoT.DeviceSimulator/`)**:
   - Isolated multi-tenant synthetic fleet generator (`--profile simulation`) authenticating with per-tenant bootstrap credentials to simulate GPS routes, LPG tank EKF curves, and smart switch events.
8. **`IoT.Tests` (`IoT.Tests/`)**:
   - Automated unit, integration, and `NetArchTest` Clean Architecture boundary verification suites.

### Directory Tree

```text
IoT.Api/
├── IoT.slnx                              # .NET 8 solution file
├── Dockerfile                            # Hardened non-root (uid 1000) API + Broker + TCP Gateway image
├── Worker.Dockerfile                     # Background retention worker image
├── Simulator.Dockerfile                  # Synthetic device simulator image
├── docker-compose.yml                    # Full production stack (PostGIS, Redis, Backup, API, Worker, Simulator)
├── .env.example                          # Complete environment configuration template
├── DEVICE-SECURITY.md                    # Device authentication, MQTTS, ACL, and network isolation guide
├── README.md
├── IoT.Domain/
│   ├── Entities/                         # Device, Tenant, Customer, User, DeviceCommand, GeoPosition, etc.
│   ├── Enums/                            # DeviceStatus, TransportType, UserRole, CommandStatus, etc.
│   └── Repositories/                     # Repository interfaces (IDeviceRepository, ISecurityRepositories)
├── IoT.Application/
│   ├── Auth/                             # Login, Register, Refresh, Logout, Password Rotation, OTP
│   ├── Commands/                         # Deterministic device command dispatch & ACK correlation
│   ├── Common/                           # MediatR behaviors, interfaces, pagination, tenant context
│   ├── Customers/                        # Hierarchical sub-tenant CustomerPath management
│   ├── Devices/                          # Provision, Claim, RotateApiKey, Unlink, Inventory queries
│   ├── Firmware/                         # Firmware binary upload, HMAC-SHA256 signing & OTA campaigns
│   ├── Fleet/                            # Geofences, trips, spatial queries & live fleet summaries
│   └── Telemetry/                        # Normalized uplink ingestion, alarms & time-series queries
├── IoT.Protocols/
│   ├── Adapters/                         # GT06, Queclink @Track, Coban, iStartek, Jointech, MQTTv5 JSON
│   ├── Contracts/                        # IDeviceProfile, IProtocolConnector, TransportMessage
│   ├── Profiles/                         # ProtocolRegistry & 30+ native/commercial device profiles
│   └── Routing/                          # TopicPatternMatcher & connector resolution
├── IoT.Infrastructure/
│   ├── Messaging/                        # EmbeddedMqttBroker, MqttTopicAcl, FirmwareOtaService
│   ├── Persistence/                      # EF Core PostGIS DbContext, Migrations, RLS interceptor, Seeders
│   ├── Security/                         # JwtTokenGenerator, password hashing, token rotation
│   ├── Services/                         # LanZeroconfConnectorService, Redis cache, MailKit SMTP
│   └── TcpGateway/                       # MultiProtocolTcpGatewayService (:5001..:5027)
├── IoT.Api/
│   ├── Controllers/                      # 18 REST API v1 controllers + McpController
│   ├── Hubs/                             # FleetHub (/hubs/fleet SignalR real-time hub)
│   ├── Middleware/                       # Exception handling, tenant RLS binding, audit & rate limits
│   ├── Services/                         # SignalRFleetNotificationService
│   └── Program.cs                        # Application composition root
├── IoT.Worker/                           # Scheduled telemetry retention background service
├── IoT.DeviceSimulator/                  # Multi-tenant MQTT & telemetry load simulator
└── IoT.Tests/                            # Unit, Integration & Clean Architecture test suites
```

---

## Step-by-Step Device Onboarding, Provisioning & Claiming Lifecycle

**IoT.Api** implements a deterministic 6-step provisioning and account-binding lifecycle shared across **[IoT.Front](https://github.com/JorgeGBeltre/IoT.Front)** and **[IoT.App](https://github.com/JorgeGBeltre/IoT.App)**:

### Step 1: Operator Authentication & Tenant Context
1. The user authenticates via `POST /api/v1/auth/login` (receiving a short-lived JWT access token scoped to `TenantId`, `CustomerId`, and `Role`, plus a rotating refresh token).
2. Every subsequent API call executes inside the caller's PostgreSQL Row-Level Security (`app.current_tenant_id`) and hierarchical `CustomerPath` boundary.

### Step 2: Hardware Discovery or Pre-Provisioning Bundle Generation
The platform supports both **App-First Discovery** (BLE GATT / SoftAP / Local LAN) and **Server-First Pre-Provisioning**:
- **Pre-Provisioning (`POST /api/v1/devices/provision`)**: Generates a registered device record, a unique per-device `ApiKey`, a short-lived `BindToken`, an `OtaHmacKey`, and ready-to-inject configuration templates for **BLE JSON Frame**, **SoftAP HTTP (`POST /ap`)**, **Local LAN (`/zeroconf/config`)**, **USB Serial**, or **Cellular TCP (`IMEI` + gateway port)**.
- **Proximity Discovery (`IoT.App` / `IoT.Front`)**: Scans the device's BLE GATT `0x0014` JSON frame (or SoftAP `GET /device` / LAN `GET /zeroconf/info`), reading `chip_id`, `device_family`, `device_code` (`0x01..0x06`), `credential_mode` (`"wifi"`, `"apn"`, or `"adopt_only"`), and factory `device_key`.

### Step 3: Credential & Claim Token Injection
The client app writes the onboarding bundle (`ssid`, `password` or `apn`, `server = MqttBroker:PublicHost`, `port = 1883` or `8883`, `account = ApiKey`, `bind_token`, `ota_key`) to the device over BLE GATT, Wi-Fi SmartConfig, SoftAP, or Local LAN.
- If the device reports `credential_mode: "adopt_only"` (already connected to Wi-Fi or auto-resolved cellular APN while unbound), the client injects only the platform broker, `ApiKey`, and `bind_token` without overwriting existing network credentials.

### Step 4: Account Claiming (`POST /api/v1/devices/claim`)
1. The mobile or web client calls `POST /api/v1/devices/claim` with the hardware identifier (`chipId` or `imei`), `deviceKey` / `claimCode`, selected `profileId`, friendly name, and optional `customerId` space assignment.
2. **IoT.Api** verifies that the device is not already bound to another tenant (`409 Device Already Bound` protection), stores the hashed/encrypted hardware `deviceKey` for LAN `AES-128-CBC` and `unlink_proof` derivation, and activates the device's per-device `ApiKey` in `EmbeddedMqttBroker`.

### Step 5: First Broker Handshake & Live Synchronization
1. The device reboots (or reconnects) to `EmbeddedMqttBroker` (`:1883` or `:8883`) presenting its `ChipId` and `ApiKey` (or connects via TCP `:5001..:5027` presenting its `IMEI`).
2. `EmbeddedMqttBroker` validates the `ApiKey` against the tenant-isolated device record, binds the session to the device's `TenantId` and `ChipId`, and enforces `MqttTopicAcl` on every `PUBLISH` and `SUBSCRIBE`.
3. Inbound `status/<ChipID>` and `telemetry/<ChipID>` frames are normalized by `ProtocolRegistry` and broadcast instantaneously over SignalR (`/hubs/fleet`) to transition the onboarding wizard in `IoT.Front` / `IoT.App` to **Device Added**.

### Step 6: Guarded Key Rotation & Authoritative Unlinking
- **API Key Rotation (`POST /api/v1/devices/{id}/rotate-key`)**: Issues a new `ApiKey`; `EmbeddedMqttBroker` rechecks open sessions every `AuthRecheckSeconds` (`60 s` default) and terminates stale sessions automatically.
- **Authoritative Unlinking (`DELETE /api/v1/devices/{id}`)**: Computes `unlink_proof = SHA256(deviceKey + ":UNLINK:" + chipId)[0..31]`, publishes `devices/<ChipID>/unlink/command` if the device is online, and records a pending unlink tombstone so an offline device is cleanly factory-reset via `CONNACK 0x87` (`ReasonString = "ACCOUNT_UNLINKED:<proof>"`) the next time it touches the broker.

---

## Embedded Multi-Tenant MQTT 3.1.1 / 5.0 Broker & Topic ACLs

### Broker Authentication & Session Revalidation

`EmbeddedMqttBroker` runs directly inside the `iot-api` process (`MQTTnet.Server`) with `AllowAnonymous = false`:

| Protocol Version | Client ID | Credential Fields | Supported Transports |
|---|---|---|---|
| **MQTT 5.0** *(Recommended)* | `<ChipID>` (e.g., `0000A1B2C3D4`) | `UserProperty("ApiKey", "<DeviceApiKey>")` + `UserProperty("ChipId", "<ChipID>")` *(or standard `Username = <DeviceApiKey>`)* | TCP `:1883`, TLS `:8883` |
| **MQTT 3.1.1** *(ESP8266 / Legacy)* | `<ChipID>` | `Username = <DeviceApiKey>` (or `<ChipID>` with `Password = <DeviceApiKey>`) | TCP `:1883`, TLS `:8883` |
| **Tenant Bootstrap Publishers** *(Simulator / Edge Gateways)* | Any unique client ID | Tenant-scoped `BootstrapCredentials` (`CARIBE-LOG`, etc.) — strictly restricted to devices owned by that exact `TenantId` | TCP `:1883`, TLS `:8883` |

### Device-Scoped Topic Topology

`MqttTopicAcl` isolates every device session to its own `<ChipID>` namespace, preventing cross-device spoofing or eavesdropping:

| Topic Pattern | Direction (Device Perspective) | Profile / Consumers | Purpose |
|---|---|---|---|
| `status/<ChipID>` | Outbound (`PUBLISH` + Retained LWT) | All MQTT Devices | Full device health, connectivity, firmware version, and channel state snapshot |
| `telemetry/<ChipID>` | Outbound (`PUBLISH`) | All MQTT Devices | Periodic diagnostic and environmental sensor telemetry |
| `telemetry/<ChipID>/gps` | Outbound (`PUBLISH`) | `GPS-ESP32`, `GPS` (ESP8266) | High-rate GNSS coordinates, speed, heading, HDOP, satellites, and cellular LBS metadata |
| `telemetry/<ChipID>/accidents` | Outbound (`PUBLISH`, QoS 1) | `GPS-ESP32`, `GPS` (ESP8266) | High-priority crash (`IMPACT`, `ROLLOVER`), harsh driving (`GTHBM`), and tow (`GTTOW`) alerts |
| `glp/telemetria/<ChipID>` | Outbound (`PUBLISH`) | `GLP_Presure` | 2D EKF liquid level (`mm`), temperature (`°C`), pressure, `liters_15c`, mass, autonomy days, and `security_guard` |
| `events/<ChipID>` | Outbound (`PUBLISH`) | All MQTT Devices | Discrete hardware events (`BUTTON_PRESS`, `PULSE_AUTO_OFF`, `TIMER_TRIGGER`, `MQTT_CONNECTED`) |
| `devices/<ChipID>/commands/ack` | Outbound (`PUBLISH`) | `Relay_Wifi_Esp32` | Deterministic command correlation (`commandId`, `sequence`, `stateVersion`, `APPLIED` / `STALE_REJECTED`) |
| `devices/<ChipID>/device_switch<N>/report` | Outbound (`PUBLISH`) | `Relay_Wifi_Esp32` (`1..4` CH) | Physical GPIO readback state confirmation (`"on"` / `"off"`) |
| `devices/<ChipID>/ticket-validation` | Outbound (`PUBLISH`) | `Toour_IoT`, `FligoV0.0.1` | NFC/QR transit fare validation requests enriched with GNSS/LBS coordinates |
| `commands/<ChipID>` | Inbound (`SUBSCRIBE`) | All MQTT Devices | Cloud-to-device actuation (`SET_POWER`, `switch<N>:on\|off\|toggle`, `startup:*`, `pulse:*`, `reset`, `status`) |
| `event/<ChipID>` | Inbound (`SUBSCRIBE`) | `Toour_IoT`, `FligoV0.0.1`, `GPS-ESP32` | Structured JSON command envelopes (`set_config`, `get_ticket`, `restart`) |
| `devices/<ChipID>/timers/command` | Inbound (`SUBSCRIBE`) | `Relay_Wifi_Esp32` | Synchronizes up to `8` persistent UTC timers (`Once`, `Repeat`, `Duration`) |
| `devices/<ChipID>/wifi/command` | Inbound (`SUBSCRIBE`) | `Relay_Wifi_Esp32` | Guarded remote Wi-Fi SSID/password adoption with 15-second rollback safety |
| `devices/<ChipID>/unlink/command` | Inbound (`SUBSCRIBE`) | All VESIS Firmwares | Authoritative cryptographic account unlinking (`unlink_proof`) |
| `ota/<ChipID>` | Inbound (`SUBSCRIBE`) | `MQTTOTAv5` / `MQTTOTA` Devices | Signed Base64-chunked firmware update stream |

### Cryptographic Account Unlinking (`unlink_proof`)

To ensure temporary Wi-Fi or cellular outages never accidentally wipe provisioned devices, VESIS firmwares only factory-reset their NVS credentials when presented with a verifiable cryptographic proof derived from their hardware `DeviceKey`:

```text
unlink_proof = LowerHex(SHA256(deviceKey + ":UNLINK:" + chipId))[0..31]
```

**IoT.Api** delivers this proof both actively (`devices/<ChipID>/unlink/command`) and passively on subsequent reconnect attempts via MQTT 5.0 `ReasonCode = 0x87 (Not Authorized)` with `ReasonString = "ACCOUNT_UNLINKED:<unlink_proof>"`.

---

## Multi-Protocol TCP Gateway & HTTP Ingestion

### Binary & ASCII TCP Listener Matrix

`MultiProtocolTcpGatewayService` opens dedicated TCP sockets inside `iot-api` for commercial cellular trackers that communicate via raw binary or ASCII frames identified by 15-digit `IMEI`:

| Host Env Variable | Default Port | Connector Name | Protocol Framing & Handshake |
|---|---|---|---|
| `TCP_GT06_PORT` | `5023` | `TCP-GT06` | `0x78 0x78` / `0x79 0x79` start bits, BCD `IMEI` login (`0x01`), GPS/LBS/Status (`0x12`, `0x13`, `0x16`, `0x22`), `CRC-ITU` validation, and binary `0x05` ACK generation |
| `TCP_MICTRACK_PORT` | `5024` | `TCP-GT06` (`Mictrack`) | Mictrack `M558G-V2` LTE Cat-M1/NB2 `0x22` / `0x26` GPS + multi-cell LBS dialect |
| `TCP_QUECLINK_PORT` | `5027` | `TCP-QUECLINK` | Queclink `@Track` ASCII (`+RESP:GTFRI`, `+RESP:GTCRA`, `+RESP:GTHBM`, `+RESP:GTTOW`, `+RESP:GTGIN/GTGOT`, `+ACK:GTHBD` heartbeat replies) and binary `HEX` (`CRC-16/XMODEM`) |
| `TCP_COBAN_PORT` | `5013` | `TCP-COBAN` | Coban `##,imei:<IMEI>,A;` login (`LOAD` ACK), `imei:<IMEI>;` heartbeats (`ON` ACK), and GPRMC telemetry frames |
| `TCP_ISTARTEK_PORT` | `5001` | `TCP-ISTARTEK` | iStartek `&&` packet framing with hex checksum verification and server ACK replies |
| `TCP_JOINTECH_PORT` | `5002` | `TCP-JOINTECH` | Jointech `JT701D` electronic seal/lock state, tamper alerts, battery percentage, and GNSS coordinates |

> [!IMPORTANT]
> Commercial binary TCP trackers do not support per-device TLS on legacy cellular firmware. Expose TCP ports `5001..5027` behind a carrier private APN, WireGuard/IPsec VPN, or firewall allowlist as documented in [DEVICE-SECURITY.md](DEVICE-SECURITY.md).

### HTTP Telemetry & Attribute Ingestion (`X-Device-Key`)

For HTTP-capable sensors, cellular webhooks, or LoRaWAN/NB-IoT bridges, `HttpIngestionController` exposes device-authenticated REST endpoints (requiring header `X-Device-Key: <DeviceApiKey>`):

- `POST /api/v1/ingest/telemetry` — Ingests a JSON telemetry dictionary and routes it through the device's configured `IDeviceProfile` or custom converter.
- `POST /api/v1/ingest/attributes` — Updates reported device attributes and metadata.
- `GET /api/v1/ingest/attributes` — Polls desired/shared cloud attributes for low-power sleeping nodes.

---

## Secure Over-The-Air (OTA) Firmware Updates

`FirmwareController` and `FirmwareOtaService` manage the complete firmware release and rollout pipeline for ESP32, ESP32-S3, and ESP8266 devices running **[MQTTOTAv5](https://github.com/JorgeGBeltre/MQTTOTAv5)** or **[MQTTOTA](https://github.com/JorgeGBeltre/MQTTOTA)**:

1. **Upload & Digest Computation (`POST /api/v1/firmware`)**:
   - Administrators upload compiled `.bin` images with version semver and `targetModel` metadata (persisted in the `/app/storage` volume).
   - **IoT.Api** computes the full-image `SHA-256` digest immediately and stores the release record.
2. **Per-Device Cryptographic Signing**:
   - When dispatching an OTA job (`POST /api/v1/firmware/{id}/deploy`), `FirmwareOtaService` signs the image digest with the target device's `OtaHmacKey` (`HMAC-SHA256`).
3. **Chunked MQTT 5.0 Delivery (`ota/<ChipID>`)**:
   - Streams Base64-encoded chunks (`part` / `totalParts`) to `ota/<ChipID>` carrying MQTT 5.0 `UserProperties`:
     - `firmware_version`: Target semantic version string
     - `sha256`: Hex-encoded full firmware SHA-256 digest
     - `hmac_sig`: Hex-encoded `HMAC-SHA256` signature verified by `MQTTOTAv5` (`ota.requireSignature(true)`) before switching boot partitions
     - `target_model`: Hardware model guard preventing cross-board flashing
4. **Live Progress & Rollback Monitoring**:
   - Tracks chunk acknowledgments, errors (`devices/<ChipID>/ota-error`), and post-reboot `FirmwareVersion` confirmation in `status/<ChipID>`, broadcasting live progress percentages over SignalR (`/hubs/fleet`).

---

## REST API & Real-Time SignalR Fleet Hub

### REST Controller Overview

All REST endpoints are versioned under `/api/v1` (`IoT.Api/Controllers/`):

| Controller | Base Route | Responsibility |
|---|---|---|
| `AuthController` | `/api/v1/auth` | Login, registration, token refresh, logout revocation, initial password change, and OTP recovery |
| `DevicesController` | `/api/v1/devices` | Inventory listing, 2-stage `provision` & `claim`, metadata updates (`PATCH`), `rotate-key`, local LAN sync, and cryptographic `DELETE` unlinking |
| `CommandsController` | `/api/v1/devices/{id}/commands` | Deterministic relay/immobilizer commands, `StartupMode`, `Pulse`, UTC timer synchronization, and command history |
| `TelemetryController` | `/api/v1/telemetry` | Time-series metrics queries, aggregated EKF tank/power charts, and OWASP-sanitized CSV exports |
| `FleetController` | `/api/v1/fleet` | Live PostGIS vehicle positions, historical route trails, trip stop/idling summaries, and circular/polygon geofences |
| `FirmwareController` | `/api/v1/firmware` | Firmware binary repository, `SHA-256` / `HMAC-SHA256` metadata, and single/batch OTA rollout campaigns |
| `ProfilesController` | `/api/v1/profiles` | Device profile catalog (`ProtocolRegistry`) and capability schemas |
| `ConvertersController` | `/api/v1/converters` | Custom `Jint` JavaScript uplink/downlink payload converters and dry-run testing |
| `BrokersController` & `GatewaysController` | `/api/v1/brokers`, `/api/v1/gateways` | Embedded MQTT broker status, active sessions, and TCP gateway port diagnostics |
| `EventsController` & `AuditController` | `/api/v1/events`, `/api/v1/audit` | Real-time device event stream, alarm acknowledgment, and immutable tenant security audit logs |
| `CustomersController` & `UsersController` | `/api/v1/customers`, `/api/v1/users` | Hierarchical sub-tenant `Customer` spaces and RBAC user management |
| `TenantSettingsController` & `DiagnosticsController` | `/api/v1/tenant-settings`, `/api/v1/diagnostics` | Organization branding/retention policies and system health diagnostics |
| `HttpIngestionController` | `/api/v1/ingest` | Device-authenticated HTTP telemetry and attribute ingestion (`X-Device-Key`) |
| `McpController` | `/api/v1/mcp` | Model Context Protocol (`MCP`) server endpoints for authorized AI/automation inspection |

### SignalR Real-Time Hub (`/hubs/fleet`)

Authenticated web and mobile clients connect to `/hubs/fleet` with their JWT token and are automatically joined to their tenant/customer group. Emitted real-time events include:
- `DeviceStatusChanged` — Online/offline presence, RSSI, active link (`WiFi` / `Ethernet` / `Cellular`), and firmware version.
- `TelemetryReceived` — Live relay channel states, power (`V`/`A`/`W`/`kWh`), LPG EKF volume (`liters_15c`, `%`), and sensor readings.
- `DevicePositionUpdated` — Live GNSS/LBS latitude, longitude, speed, heading, ignition, and motion state.
- `CommandAckReceived` — Deterministic hardware confirmation (`APPLIED` / `STALE_REJECTED` / `FAILED`) with `stateVersion`.
- `DeviceAlertTriggered` — High-priority crash, rollover, geofence breach, tow, seismic, or cellular jamming alarms.
- `OtaProgressUpdated` — Chunk-by-chunk OTA transfer progress and completion status.

---

## Step-by-Step Configuration (`.env`)

1. Copy `.env.example` to `.env` inside `IoT.Api/`:
   ```bash
   cp .env.example .env
   ```
2. Replace all placeholder secrets before starting production containers (`iot-api` intentionally refuses to boot if required production secrets are missing):

| Variable | Description | Default / Example |
|---|---|---|
| `POSTGRES_DB` | PostgreSQL + PostGIS database name | `iot_platform_db` |
| `POSTGRES_USER` | Superuser account used exclusively for EF migrations & RLS setup | `iot_admin` |
| `POSTGRES_PASSWORD` | Superuser PostgreSQL password (**Required**) | Strong random secret |
| `APP_DB_USER` | Runtime `NOBYPASSRLS` PostgreSQL role enforcing tenant RLS | `iot_app` |
| `APP_DB_PASSWORD` | Password for the `iot_app` runtime database role (**Required**) | Strong random secret |
| `REDIS_PASSWORD` | Redis 7 authentication password (`--requirepass`, **Required**) | Strong random secret |
| `JWT_SECRET` | Symmetric `HMAC-SHA256` signing key (`>= 32` cryptographically random chars, **Required**) | 64-char random secret |
| `SEED_ADMIN_PASSWORD` | Initial bootstrap admin password (forced rotation on first login, **Required**) | Strong initial password |
| `FRONTEND_ORIGIN` | Allowed CORS origin for **[IoT.Front](https://github.com/JorgeGBeltre/IoT.Front)** (**Required** in production) | `http://localhost:3000` or `https://app.example.com` |
| `ALLOWED_HOSTS` | Semicolon-separated allowed HTTP `Host` headers | `localhost;api.example.com` |
| `BOOTSTRAP_TENANT_CODE` | Default seeded organization code on a clean database | `CARIBE-LOG` |
| `BOOTSTRAP_ADMIN_EMAIL` | Default seeded administrator email | `admin@iot.caribe` |
| `API_PORT` | Host port mapped to the REST API & SignalR hub | `5000` |
| `MQTT_PORT` | Host port mapped to `EmbeddedMqttBroker` (plain TCP) | `1883` |
| `MQTT_PUBLIC_HOST` | Public hostname/IP injected into device provisioning bundles | `localhost` or `mqtt.example.com` |
| `MQTT_TLS` | Enables MQTTS TLS listener on `:8883` using `./mqtt-certs/broker.pfx` | `false` (`true` in production) |
| `MQTTS_PORT` | Host port mapped to `EmbeddedMqttBroker` (TLS) | `8883` |
| `MQTT_DISABLE_PLAINTEXT` | Closes `:1883` when `MQTT_TLS=true` so only MQTTS `:8883` is accepted | `false` |
| `MQTT_BOOTSTRAP_KEY_CARIBE` | Tenant-scoped bootstrap MQTT key for `CARIBE-LOG` simulator/tools (**Required**) | Random secret |
| `TCP_GT06_PORT` | Host TCP port for GT06 / Concox / SEEWORLD / Benway / X3Tech trackers | `5023` |
| `TCP_MICTRACK_PORT` | Host TCP port for Mictrack `M558G-V2` LTE trackers | `5024` |
| `TCP_QUECLINK_PORT` | Host TCP port for Queclink `@Track` (`GV50CG`, `GV55`, `GV300`) trackers | `5027` |
| `TCP_COBAN_PORT` | Host TCP port for Coban (`TK103`, `TK303G`) trackers | `5013` |
| `TCP_ISTARTEK_PORT` | Host TCP port for iStartek (`VT100`..`VT900`, `PT60`) trackers | `5001` |
| `TCP_JOINTECH_PORT` | Host TCP port for Jointech (`JT701D`) electronic cargo locks | `5002` |
| `SMTP_SERVER` / `SMTP_PORT` | SMTP relay host and port for MailKit OTP emails | `smtp.gmail.com` / `587` |

---

## Step-by-Step Local Development (`.NET 8 SDK`)

### Prerequisites
- [.NET 8.0 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) (`>= 8.0.100`)
- Running PostgreSQL 16 + PostGIS 3.4 and Redis 7 instances (or start only `iot-postgres` and `iot-redis` via Docker Compose)

### Build & Run Steps

1. **Restore and compile the entire solution**:
   ```bash
   dotnet build IoT.slnx
   ```

2. **Start the API, Embedded MQTT Broker, SignalR Hub & TCP Gateways**:
   ```bash
   dotnet run --project IoT.Api/IoT.Api.csproj
   ```

3. **Start the Background Retention Worker** *(optional in local dev)*:
   ```bash
   dotnet run --project IoT.Worker/IoT.Worker.csproj
   ```

4. **Start the Synthetic Device Simulator** *(optional)*:
   ```bash
   dotnet run --project IoT.DeviceSimulator/IoT.DeviceSimulator.csproj
   ```

---

## Production Deployment with Docker Compose

`docker-compose.yml` orchestrates the hardened multi-container stack (`iot-postgres` with PostGIS 3.4, `iot-redis` with `--requirepass`, `iot-postgres-backup` automated `pg_dump` rotation, non-root `iot-api` with `cap_drop: ALL`, and `iot-worker`):

1. **Configure `.env`** (see [Step-by-Step Configuration](#step-by-step-configuration-env)) and optionally place your MQTTS certificate at `./mqtt-certs/broker.pfx` if `MQTT_TLS=true`.

2. **Build and launch all core services**:
   ```bash
   docker compose up -d --build
   ```

3. **Inspect live container health and logs**:
   ```bash
   docker compose ps
   docker compose logs -f iot-api
   ```

4. **Optionally launch the multi-tenant fleet simulator**:
   ```bash
   docker compose --profile simulation up -d iot-simulator
   ```

5. **Stop the stack**:
   ```bash
   docker compose down
   ```

### Exposed Service Endpoints

| Endpoint | Default URL / Address | Purpose |
|---|---|---|
| **REST API v1** | `http://localhost:5000/api/v1` | Primary REST API consumed by `IoT.Front` & `IoT.App` |
| **Swagger / OpenAPI UI** | `http://localhost:5000/` *(Development)* | Interactive REST API explorer |
| **Liveness Healthcheck** | `http://localhost:5000/health` | Container and load-balancer health probe |
| **SignalR Fleet Hub** | `http://localhost:5000/hubs/fleet` | Real-time WebSocket streaming hub |
| **Embedded MQTT 3.1.1 / 5.0** | `mqtt://localhost:1883` / `mqtts://localhost:8883` | Native ESP32, ESP32-S3 & ESP8266 device broker |
| **Multi-Protocol TCP Gateways** | `tcp://localhost:5001,5002,5013,5023,5024,5027` | Commercial GPS & cargo-lock binary/ASCII listeners |

---

## Automated Testing & Architecture Verification

Run the complete unit, integration, and `NetArchTest` Clean Architecture test suite from the repository root:

```bash
dotnet test IoT.slnx
```

---

## License

This project is licensed under the **MIT License**.

---

## Contact

Author: **Jorge Gaspar Beltre Rivera**  
Project: **IoT.Api — Unified Multi-Tenant IoT Platform Backend & Broker**

<p align="center">
  <a href="https://www.linkedin.com/in/jorge-gaspar-beltre-rivera/" target="_blank"><img src="https://user-images.githubusercontent.com/74038190/235294012-0a55e343-37ad-4b0f-924f-c8431d9d2483.gif" alt="LinkedIn" width="100"></a>
  <a href="https://github.com/JorgeGBeltre" target="_blank"><img src="https://user-images.githubusercontent.com/74038190/212257468-1e9a91f1-b626-4baa-b15d-5c385dfa7ed2.gif" alt="GitHub" width="100"></a>
  <a href="mailto:Jorgegaspar3021@gmail.com"><img src="https://user-images.githubusercontent.com/74038190/216122065-2f028bae-25d6-4a3c-bc9f-175394ed5011.png" alt="E-Mail" width="100"></a>
</p>

## Support

This project is developed independently. Even a small contribution helps me dedicate more time to development, testing, and releasing new features.

<p align="center">
  <a href="https://www.paypal.com/donate/?hosted_button_id=2VLA8BWT967LU">
    <img src="https://www.paypalobjects.com/webstatic/icon/pp258.png"
         alt="Donate with PayPal"
         height="60">
  </a>
</p>
