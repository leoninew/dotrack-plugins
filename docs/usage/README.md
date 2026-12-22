English | [简体中文](README.zh-CN.md)

# Dotrack Official Plugin Manuals

This directory contains user manuals for official Dotrack plugins. Each plugin can be installed and upgraded independently on demand.

## Plugin Directory

| Plugin | Command | Purpose | Manual |
| --- | --- | --- | --- |
| **Dotrack Mirror** (`dotrack-plugin-mirror`) | `dotrack mirror` / `dotrack m` | Cross-network remote command execution and streaming file/directory transfer (no public IP or inbound ports required) | [Open Mirror User Manual](en/dotrack-plugin-mirror/README.md) |

## Getting Plugins

Regardless of installation route, the CLI entry point is always **`dotrack`**:

1. **Download an All-in-One Plugin Archive (Ready Out of the Box)**
   Selected plugins provide platform archives (`.zip` / `.tar.gz`) that bundle both `dotrack` and the plugin itself with no `.NET SDK` required. See each plugin's manual for details.

2. **Install the `dotrack` Host First, Then Install Plugins (Best for Multi-Plugin Setups)**
   ```bash
   # Online from NuGet
   dotrack plugin install <plugin-id>

   # Offline from a downloaded .nupkg
   dotrack plugin install ./<plugin-id>.<version>.nupkg
   ```
   For installing the `dotrack` host (installer script, `dotnet tool`, or standalone archive), managing profiles, configuring private sources, and administering plugins, see the [Dotrack User Manual](https://github.com/leoninew/dotrack/blob/develop/docs/usage/README.md).
