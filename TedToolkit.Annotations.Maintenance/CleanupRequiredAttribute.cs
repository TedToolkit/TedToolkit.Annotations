// -----------------------------------------------------------------------
// <copyright file="CleanupRequiredAttribute.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Maintenance;

/// <summary>
/// Marks code that is correct but should be simplified, removed, or reorganized.
/// </summary>
/// <param name="reason">The cleanup work that is required.</param>
public class CleanupRequiredAttribute(string reason) : MaintenanceAttribute(reason);