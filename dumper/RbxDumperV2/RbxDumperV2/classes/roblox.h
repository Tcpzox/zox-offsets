#pragma once

namespace Roblox {
	vector<uintptr_t> GetChildren(uintptr_t instance);

	// Same as GetChildren(instance)[index], but 0 when the child is not there.
	// The dump game has every child the scans want; a real game does not, and
	// indexing an empty vector kills the whole dump.
	uintptr_t GetChild(uintptr_t instance, size_t index);
	string GetName(uintptr_t instance);
	string GetClassN(uintptr_t instance);
	uintptr_t FindFirstChild(uintptr_t instance, string name);
}
