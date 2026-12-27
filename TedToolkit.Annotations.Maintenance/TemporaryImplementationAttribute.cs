// -----------------------------------------------------------------------
// <copyright file="TemporaryImplementationAttribute.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Maintenance;

/// <summary>
/// Marks a deliberately incomplete implementation.
/// </summary>
/// <param name="reason">The reason this implementation is temporary.</param>
public class TemporaryImplementationAttribute(string reason)
    : MaintenanceAttribute(reason);