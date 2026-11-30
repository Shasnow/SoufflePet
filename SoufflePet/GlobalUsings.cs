// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

// 宿主显式消费 Core 分层：统一在此声明，避免各文件散落重复 using。
global using SoufflePet.Core.Abstractions;
global using SoufflePet.Core.Chat;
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

// 宿主自身分层
global using SoufflePet.Hosting;
global using SoufflePet.Presentation.Native;
global using SoufflePet.Presentation.Pet;
global using SoufflePet.Presentation.Pet.Detection;
global using SoufflePet.Presentation.Tray;
global using SoufflePet.Presentation.Windows;
global using SoufflePet.Presentation.Windows.Web;
global using SoufflePet.Presentation.Web.Bridge;
global using SoufflePet.Presentation.Web.Dto;
global using SoufflePet.Presentation.Web.Rpc;
global using SoufflePet.Presentation.Web.Theme;
