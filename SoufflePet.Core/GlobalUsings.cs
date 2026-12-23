// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

// Core 内部统一引用：确保分层前缀 SoufflePet.Core.* 在项目内可见。
// 外部项目（宿主、测试）需显式 using 对应子命名空间。
global using SoufflePet.Core.Abstractions;
global using SoufflePet.Core.Agent;
global using SoufflePet.Core.Chat;
global using SoufflePet.Core.Conversation;
global using SoufflePet.Core.Infrastructure;
global using SoufflePet.Core.Models;
global using SoufflePet.Core.Services;
global using SoufflePet.Core.Services.Files;
global using SoufflePet.Core.Services.Live2D;
global using SoufflePet.Core.Services.Llm;
global using SoufflePet.Core.Services.Mcp;
global using SoufflePet.Core.Services.Memory;
global using SoufflePet.Core.Services.Platforms;
global using SoufflePet.Core.Services.Plugins;
global using SoufflePet.Core.Services.Scheduling;
global using SoufflePet.Core.Services.Skills;
global using SoufflePet.Core.Services.Statistics;
global using SoufflePet.Core.Services.Subagents;
global using SoufflePet.Core.Services.Tools;
global using SoufflePet.Core.Services.Users;
global using SoufflePet.Core.Utils;
