using System;
using System.Collections.Generic;
using System.Linq;
using SmartAddresser.Editor.Core.Models.LayoutRules;
using SmartAddresser.Editor.Core.Models.LayoutRules.AddressRules;
using SmartAddresser.Editor.Foundation.AddressableAdapter;
using SmartAddresser.Editor.Foundation.AssetDatabaseAdapter;
using SmartAddresser.Editor.Foundation.SemanticVersioning;
using UnityEditor.AddressableAssets.Settings;
using Version = SmartAddresser.Editor.Foundation.SemanticVersioning.Version;

namespace SmartAddresser.Editor.Core.Models.Services
{
    public sealed class ApplyLayoutRuleService
    {
        private readonly IAddressableAssetSettingsAdapter _addressableSettingsAdapter;
        private readonly IAssetDatabaseAdapter _assetDatabaseAdapter;
        private readonly LayoutRuleContext[] _layoutRules;
        private readonly IVersionExpressionParser _versionExpressionParser;

        public ApplyLayoutRuleService(
            LayoutRule layoutRule,
            IVersionExpressionParser versionExpressionParser,
            IAddressableAssetSettingsAdapter addressableSettingsAdapter,
            IAssetDatabaseAdapter assetDatabaseAdapter
        ) : this(new[] { layoutRule }, versionExpressionParser, addressableSettingsAdapter, assetDatabaseAdapter)
        {
        }

        public ApplyLayoutRuleService(
            IEnumerable<LayoutRule> layoutRules,
            IVersionExpressionParser versionExpressionParser,
            IAddressableAssetSettingsAdapter addressableSettingsAdapter,
            IAssetDatabaseAdapter assetDatabaseAdapter
        )
        {
            _layoutRules = layoutRules.Select(x => new LayoutRuleContext(x)).ToArray();
            _addressableSettingsAdapter = addressableSettingsAdapter;
            _versionExpressionParser = versionExpressionParser;
            _assetDatabaseAdapter = assetDatabaseAdapter;
        }

        /// <summary>
        ///     Apply the layout rule to the addressable settings for all assets.
        /// </summary>
        public void ApplyAll(bool doSetup)
        {
            foreach (var layoutRule in _layoutRules)
                if (doSetup)
                    layoutRule.LayoutRule.Setup();

            // Add all entries to the addressable asset system.
            var removeTargetAssetGuids = new List<string>();
            foreach (var assetPath in _assetDatabaseAdapter.GetAllAssetPaths())
            {
                var guid = _assetDatabaseAdapter.AssetPathToGUID(assetPath);
                var result = TryAddEntryWithAnyRule(guid, false);

                if (!result)
                    removeTargetAssetGuids.Add(guid);
            }

            // If the address is not assigned by the LayoutRule and the entry belongs to the AddressableGroup under Control, remove the entry.
            var controlGroupNames = new HashSet<string>(_layoutRules
                                                        .SelectMany(x => x.ControlledAddressRules)
                                                        .Where(x => x.AddressableGroup != null)
                                                        .Select(x => x.AddressableGroup.Name));
            foreach (var guid in removeTargetAssetGuids)
            {
                var entryAdapter = _addressableSettingsAdapter.FindAssetEntry(guid);
                if (entryAdapter == null)
                    continue;

                if (controlGroupNames.Contains(entryAdapter.GroupName))
                    _addressableSettingsAdapter.RemoveEntry(guid, false);
            }

            _addressableSettingsAdapter.InvokeBatchModificationEvent();
        }

        private bool IsControlGroup(string groupName)
        {
            // Read the group names every time instead of caching them, since the groups can be renamed
            // without changing the rules.
            foreach (var layoutRule in _layoutRules)
            foreach (var addressRule in layoutRule.ControlledAddressRules)
            {
                var group = addressRule.AddressableGroup;
                if (group != null && group.Name == groupName)
                    return true;
            }

            return false;
        }

        private bool TryProvideAddressAndAddressableGroup(
            LayoutRuleContext layoutRule,
            string assetPath,
            Type assetType,
            bool isFolder,
            bool doSetup,
            out string address,
            out AddressableAssetGroup addressableGroup
        )
        {
            if (doSetup)
                return layoutRule.LayoutRule.TryProvideAddressAndAddressableGroup(assetPath,
                    assetType,
                    isFolder,
                    true,
                    out address,
                    out addressableGroup);

            // Same as LayoutRule.TryProvideAddressAndAddressableGroup, but only iterates the controlled rules.
            foreach (var addressRule in layoutRule.ControlledAddressRules)
            {
                if (addressRule.TryProvideAddress(assetPath, assetType, isFolder, out address))
                {
                    addressableGroup = addressRule.AddressableGroup;
                    return true;
                }
            }

            address = null;
            addressableGroup = null;
            return false;
        }

        public void Apply(string assetGuid, bool doSetup, bool invokeModificationEvent)
        {
            var result = TryAddEntryWithAnyRule(assetGuid, doSetup);

            // If the address is not assigned by the LayoutRule and the entry belongs to the AddressableGroup under Control, remove the entry.
            if (!result)
            {
                var entryAdapter = _addressableSettingsAdapter.FindAssetEntry(assetGuid);
                if (entryAdapter != null && IsControlGroup(entryAdapter.GroupName))
                    _addressableSettingsAdapter.RemoveEntry(assetGuid, false);
            }

            if (invokeModificationEvent)
                _addressableSettingsAdapter.InvokeBatchModificationEvent();
        }

        private bool TryAddEntryWithAnyRule(string assetGuid, bool doSetup)
        {
            if (_layoutRules.Length == 0)
                return false;

            // Resolve the asset information only once per asset, not once per layout rule.
            var assetPath = _assetDatabaseAdapter.GUIDToAssetPath(assetGuid);
            var assetType = _assetDatabaseAdapter.GetMainAssetTypeAtPath(assetPath);
            var isFolder = _assetDatabaseAdapter.IsValidFolder(assetPath);

            foreach (var layoutRule in _layoutRules)
            {
                if (TryAddEntry(layoutRule,
                                assetGuid,
                                assetPath,
                                assetType,
                                isFolder,
                                doSetup,
                                false,
                                layoutRule.LayoutRule.Settings.VersionExpression.Value))
                    return true;
            }

            return false;
        }

        /// <summary>
        ///     Apply the layout rule to the addressable settings.
        /// </summary>
        /// <param name="assetGuid"></param>
        /// <param name="doSetup">
        ///     If true, setup rules before providing.
        ///     When you call this method multiple times, set this false and call <see cref="Setup" /> before.
        ///     If you call this method only once, set this true and don't call <see cref="Setup" />.
        /// </param>
        /// <param name="invokeModificationEvent">
        ///     If true, call <see cref="AddressableAssetSettings.OnModification" /> after
        ///     creating or moving.
        /// </param>
        /// <param name="versionExpression"></param>
        /// <returns>
        ///     If the layout rule was applied to the addressable asset system, return true.
        ///     Returns false if no suitable layout rule was found.
        /// </returns>
        private bool TryAddEntry(
            LayoutRuleContext layoutRule,
            string assetGuid,
            string assetPath,
            Type assetType,
            bool isFolder,
            bool doSetup,
            bool invokeModificationEvent,
            string versionExpression = null
        )
        {
            // If the layout rule was not found, return false.
            if (!TryProvideAddressAndAddressableGroup(layoutRule,
                                                      assetPath,
                                                      assetType,
                                                      isFolder,
                                                      doSetup,
                                                      out var address,
                                                      out var addressableGroup))
                return false;

            // If the layout rule is found but the addressable asset group has already been destroyed, return false.
            if (addressableGroup == null)
                return false;

            // Check the version if it is specified.
            if (!string.IsNullOrEmpty(versionExpression))
            {
                var comparator = _versionExpressionParser.CreateComparator(versionExpression);
                var versionText = layoutRule.LayoutRule.ProvideVersion(assetPath, assetType, isFolder, address, addressableGroup, doSetup);

                if (string.IsNullOrEmpty(versionText) && layoutRule.LayoutRule.Settings.ExcludeUnversioned.Value)
                    return false;

                // If the version is not satisfied, return false.
                if (!string.IsNullOrEmpty(versionText)
                    && Version.TryCreate(versionText, out var version)
                    && !comparator.IsSatisfied(version))
                    return false;
            }

            // Set group and address.
            var entryAdapter =
                _addressableSettingsAdapter.CreateOrMoveEntry(addressableGroup.Name, assetGuid, invokeModificationEvent);
            entryAdapter.SetAddress(address, invokeModificationEvent);

            // Provide labels with addressable context (address and group).
            var labels = layoutRule.LayoutRule.ProvideLabels(assetPath, assetType, isFolder, address, addressableGroup, doSetup);
            
            // Add labels to addressable settings if not exists.
            var addressableLabels = _addressableSettingsAdapter.GetLabels();
            foreach (var label in labels)
                if (!addressableLabels.Contains(label))
                    _addressableSettingsAdapter.AddLabel(label, invokeModificationEvent);

            // Rewrite the labels only when they have changed.
            // Removing and re-adding unchanged labels marks the entry dirty, which invalidates
            // the settings hash and the FindAssetEntry cache, and makes the next lookup very slow.
            // The labels are compared as a set, since the enumeration order of a HashSet is not guaranteed.
            // When rewriting, add them in ordinal order, which is the same as the serialized order.
            var newLabels = labels.ToArray();
            Array.Sort(newLabels, string.CompareOrdinal);
            var entryLabels = entryAdapter.Labels;
            if (!entryLabels.SetEquals(newLabels))
            {
                var oldLabels = entryLabels.ToArray();
                foreach (var label in oldLabels)
                    entryAdapter.SetLabel(label, false, invokeModificationEvent);

                foreach (var label in newLabels)
                    entryAdapter.SetLabel(label, true, invokeModificationEvent);
            }

            return true;
        }

        public void InvokeBatchModificationEvent()
        {
            _addressableSettingsAdapter.InvokeBatchModificationEvent();
        }

        private readonly struct LayoutRuleContext
        {
            public LayoutRuleContext(LayoutRule layoutRule)
            {
                LayoutRule = layoutRule;
                ControlledAddressRules = layoutRule.AddressRules.Where(x => x.Control.Value).ToArray();
            }

            public LayoutRule LayoutRule { get; }

            // Address rules that are not under control never provide an address, and most of the rules are often
            // not under control, so skipping them greatly reduces the time to apply to many assets.
            // They are collected when the service is created, so create a new service if the rules are changed.
            public AddressRule[] ControlledAddressRules { get; }
        }
    }
}
