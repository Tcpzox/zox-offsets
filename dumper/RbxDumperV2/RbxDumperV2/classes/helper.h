#pragma once

#include <cctype>

template<typename T>
class BasicScanConfig {
public:
	string name;
	string catagory;

	vector<uintptr_t> targetInstances;
	vector<T> expectedValues;

	uintptr_t start = 0x0;
	uintptr_t end = 0x1000;
	uintptr_t step = 0x1;

	bool doubleRead = false;
	float elipson = 0.001f;

	BasicScanConfig(string name, string catagory, vector<uintptr_t> targetInstances, vector<T> expectedValues, uintptr_t start = 0x0, uintptr_t end = 0x1000, uintptr_t step = 0x1, bool doubleRead = false, float elipson = 0.001f) {
		this->name = name;
		this->catagory = catagory;
		this->targetInstances = targetInstances;
		this->expectedValues = expectedValues;
		this->start = start;
		this->end = end;
		this->step = step;
		this->doubleRead = doubleRead;
		this->elipson = elipson;
	}
};

class RTTIScanConfig {
public:
	string name;
	string catagory;
	string type;

	vector<uintptr_t> targetInstances;
	vector<string> expectedValues;

	uintptr_t start = 0x0;
	uintptr_t end = 0x1000;
	uintptr_t step = 0x1;

	RTTIScanConfig(string name, string catagory, vector<uintptr_t> targetInstances, vector<string> expectedValues, string type = "unknown", uintptr_t start = 0x0, uintptr_t end = 0x1000, uintptr_t step = 0x1) {
		this->name = name;
		this->catagory = catagory;
		this->targetInstances = targetInstances;
		this->expectedValues = expectedValues;
		this->start = start;
		this->end = end;
		this->step = step;
		this->type = type;
	}
};

namespace Helper {
	// The dump game names some parts after numbers ("52", "12.5"), and the scans
	// read those names with stoi/stod. Another game has no such part, the name is
	// then not a number, and the throw used to end the whole dump.
	inline int SafeStoi(const string& value, const int fallback = 0)
	{
		try { return std::stoi(value); } catch (...) { return fallback; }
	}

	inline double SafeStod(const string& value, const double fallback = 0.0)
	{
		try { return std::stod(value); } catch (...) { return fallback; }
	}

	inline bool IsHashString(const string& value)
	{
		if (value.size() != 32) return false;

		for (const char c : value) {
			if (!isxdigit(static_cast<unsigned char>(c))) return false;
		}

		return true;
	}

	// Roblox stores the player's locale as a short tag such as en_us. The dump game
	// sets a chosen value, so a different game reports its own — match the shape of
	// a locale instead of one game's language.
	inline bool IsLocaleString(const string& value)
	{
		static const string tags[] = {
			"en_us", "en_gb", "es_es", "es_mx", "pt_br", "pt_pt", "fr_fr", "de_de",
			"ru_ru", "tr_tr", "pl_pl", "ko_kr", "ja_jp", "zh_cn", "zh_tw", "zh_hk",
			"it_it", "id_id", "hi_in", "th_th", "vi_vn", "uk_ua", "ar_001", "en_ph",
			"ro_ro", "nl_nl", "sv_se", "fi_fi", "da_dk", "nb_no", "cs_cz", "hu_hu",
			"el_gr", "bg_bg", "hr_hr", "sk_sk", "sl_si", "lt_lt", "lv_lv", "et_ee",
			"ms_my", "bn_bd", "fa_ir"
		};

		for (const auto& tag : tags) {
			if (value == tag) return true;
		}

		return false;
	}

	// Finds a string field by the shape of its value, for the keys the dump game
	// used to pin with a fixed value (a script hash, a language). Works in any game.
	inline RbxDumper::Offset DoShapeStringScan(
		const uintptr_t object,
		const string& name,
		const string& catagory,
		bool (*predicate)(const string&),
		const uintptr_t start = 0x0,
		const uintptr_t end = 0x1000,
		const uintptr_t step = 0x8)
	{
		if (object) {
			for (uintptr_t i = start; i < end; i += step) {
				try {
					const string value = Mem::ReadString(object + i);
					if (!predicate(value)) continue;

					Globals::offsets.add(name, catagory, i, "string");
					Logger::Log(Logger::Level::Info, "[shape] " + catagory + "::" + name + " = " + value);
					return RbxDumper::Offset(name, catagory, i, "string");
				}
				catch (...) {}
			}
		}

		Logger::Log(Logger::Level::Warning, "No offset found for " + catagory + "::" + name + " (shape scan)");
		Globals::offsets.add(name, catagory, 0, "string");
		return RbxDumper::Offset(name, catagory, 0, "string");
	}

	inline string NormalizeTypeName(const string& input)
	{
		string result = input;

		if (result.rfind("struct ", 0) == 0)
			result.erase(0, 7);

		if (result.rfind("class ", 0) == 0)
			result.erase(0, 6);

		size_t pos = result.find("std::basic_string");
		if (pos != string::npos)
			result = "string";

		return result;
	}

	template<typename T>
	inline RbxDumper::Offset DoBasicScan(BasicScanConfig<T> config)
	{
		string typeString = NormalizeTypeName(typeid(T).name());

		for (uintptr_t i = config.start; i < config.end; i += config.step) {
			bool allMatch = true;

			for (size_t j = 0; j < config.targetInstances.size(); j++) {
				uintptr_t addressToCheck = config.targetInstances[j] + i;
				T valueAtAddress;

				if constexpr (is_same_v<T, string>)
				{
					if (config.doubleRead) {
						uintptr_t firstRead = Mem::Read<uintptr_t>(addressToCheck);
						addressToCheck = firstRead;
					}

					valueAtAddress = Mem::ReadString(addressToCheck);
				}
				else {
					valueAtAddress = Mem::Read<T>(addressToCheck);
				}

				if constexpr (is_floating_point_v<T>) {
					T expected = config.expectedValues[j];
					if (isnan(valueAtAddress) || abs(valueAtAddress - expected) > config.elipson) {
						allMatch = false;
						break;
					}
				}
				else {
					if (valueAtAddress != config.expectedValues[j]) {
						allMatch = false;
						break;
					}
				}
			}

			if (allMatch) {
				RbxDumper::Offset offset(config.name, config.catagory, i, typeString);
				Globals::offsets.add(offset);
				return offset;
			}
		}

		Logger::Log(Logger::Level::Warning, "No offset found for " + config.catagory + "::" + config.name);

		RbxDumper::Offset offset(config.name, config.catagory, 0, typeString);
		Globals::offsets.add(offset);
		return offset;
	}

	RbxDumper::Offset DoRTTIScan(RTTIScanConfig config);
	
	std::vector<uintptr_t> ScanStringRuntime(const std::string& target, uintptr_t maxScanSize = 0x10000000);
	std::vector<uintptr_t> ScanXrefsRuntime(uintptr_t targetAddress, uintptr_t maxScanSize = 0x8000000);
	std::vector<Dissasembler::Instruction> DisassembleRuntime(uintptr_t address, size_t size, size_t bytesAbove = 0);
	std::vector<Dissasembler::Instruction> FindStringRuntime(const std::string& targetString, size_t bytesAbove = 100, size_t bytesTotal = 200);
}
