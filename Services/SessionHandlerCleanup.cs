using DeejNG.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DeejNG.Services
{
    // Decides which registered session event handlers are no longer needed. SyncMuteStates
    // registers one for every app target on every channel, not only the first one, so the
    // check has to cover every target too; otherwise secondary apps on a channel lose their
    // external mute updates once cleanup unregisters them from Windows.
    public static class SessionHandlerCleanup
    {
        public static HashSet<string> MappedApplications(IEnumerable<IEnumerable<AudioTarget>> targetGroups)
        {
            var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in targetGroups)
            {
                foreach (var target in group)
                {
                    if (!target.IsInputDevice && !string.IsNullOrWhiteSpace(target.Name))
                    {
                        mapped.Add(target.Name.Trim().ToLowerInvariant());
                    }
                }
            }
            return mapped;
        }

        public static List<string> SelectStale(IEnumerable<string> registeredTargets, ISet<string> mappedApplications)
        {
            return registeredTargets
                .Where(t => !mappedApplications.Contains(t))
                .ToList();
        }
    }
}
