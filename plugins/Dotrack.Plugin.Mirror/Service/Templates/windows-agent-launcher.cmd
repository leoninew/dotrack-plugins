@echo off
rem Managed by Dotrack Mirror service (schemaVersion=1)
setlocal
{{MKDIR_BLOCK}}{{ENV_BLOCK}}{{COMMAND_LINE}} >> "{{LOG_FILE_PATH}}" 2>&1
