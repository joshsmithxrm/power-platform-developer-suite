using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace PPDS.Auth.Profiles;

/// <summary>An editable snapshot of an explicitly opened durable profile store. Use a fresh snapshot after a successful save.</summary>
public sealed class ProfileStoreSnapshot
{
    private readonly Dictionary<Guid, AuthProfile> _profiles;

    internal ProfileStoreSnapshot(DurableProfileDocument document, string baseline, string originPath)
    {
        _profiles = document.Profiles;
        Profiles = new ReadOnlyDictionary<Guid, AuthProfile>(_profiles);
        ActiveProfileId = document.ActiveProfileId;
        Baseline = baseline;
        OriginPath = originPath;
    }

    internal string Baseline { get; }
    internal string OriginPath { get; }
    internal bool Saved { get; set; }

    /// <summary>Editable record metadata, keyed by permanent read-only profile IDs.</summary>
    public IReadOnlyDictionary<Guid, AuthProfile> Profiles { get; }

    /// <summary>The active record, or null when no record is selected.</summary>
    public Guid? ActiveProfileId { get; set; }

    /// <summary>Creates a new saved-record identity, copying the supplied metadata. A zero index requests the next index.</summary>
    public Guid Add(AuthProfile metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var copy = metadata.Clone();
        if (copy.Index == 0)
            copy.Index = checked(_profiles.Values.Select(p => p.Index).DefaultIfEmpty().Max() + 1);
        var id = Guid.NewGuid();
        _profiles.Add(id, copy);
        return id;
    }

    /// <summary>Removes the named record and clears its selection if active. Other profiles and settings are preserved.</summary>
    public bool Remove(Guid profileId)
    {
        if (!_profiles.Remove(profileId)) return false;
        if (ActiveProfileId == profileId) ActiveProfileId = null;
        return true;
    }
}

