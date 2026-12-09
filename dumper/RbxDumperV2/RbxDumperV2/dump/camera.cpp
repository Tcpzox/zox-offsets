#include "../globals.h"

namespace
{
	constexpr uintptr_t cameraScanEnd = 0x1000;
	constexpr uintptr_t framePositionDelta = 0x24; // 9 rotation floats, then the position

	bool isFinite(const float value)
	{
		return !std::isnan(value) && !std::isinf(value);
	}

	bool isRotationMatrix(const float* m)
	{
		const auto dot = [&](const int a, const int b) {
			return m[a * 3] * m[b * 3] + m[a * 3 + 1] * m[b * 3 + 1] + m[a * 3 + 2] * m[b * 3 + 2];
		};

		for (int i = 0; i < 3; i++) {
			if (std::abs(dot(i, i) - 1.0f) > 0.01f) {
				return false;
			}
		}

		if (std::abs(dot(0, 1)) > 0.01f) return false;
		if (std::abs(dot(0, 2)) > 0.01f) return false;
		if (std::abs(dot(1, 2)) > 0.01f) return false;

		const float determinant =
			m[0] * (m[4] * m[8] - m[5] * m[7]) -
			m[1] * (m[3] * m[8] - m[5] * m[6]) +
			m[2] * (m[3] * m[7] - m[4] * m[6]);

		return determinant > 0.99f && determinant < 1.01f;
	}

	bool isPlausiblePosition(const Vector3& position)
	{
		return isFinite(position.x) && isFinite(position.y) && isFinite(position.z) &&
			std::abs(position.x) < 1.0e7f &&
			std::abs(position.y) < 1.0e7f &&
			std::abs(position.z) < 1.0e7f;
	}

	// Every camera holds a CFrame: three unit-length, perpendicular rows, and the
	// position 0x24 further on. Looking for that shape works in any game; the old
	// scan looked for the spawn position of one dump game and found nothing
	// anywhere else.
	uintptr_t findCameraFrame(const uintptr_t camera)
	{
		for (uintptr_t offset = 0; offset < cameraScanEnd; offset += sizeof(float)) {
			float rotation[9]{};
			for (int i = 0; i < 9; i++) {
				rotation[i] = Mem::Read<float>(camera + offset + i * sizeof(float));
			}

			if (!isRotationMatrix(rotation)) continue;
			if (!isPlausiblePosition(Mem::Read<Vector3>(camera + offset + framePositionDelta))) continue;

			return offset;
		}

		return 0;
	}

	// The camera keeps the field of view in radians and, next to it, the image
	// plane depth 1 / (2 * tan(fov / 2)). A matching pair is a field of view, in
	// any game, without knowing the game's value.
	bool findFieldOfView(const uintptr_t camera, uintptr_t& fovOffset, uintptr_t& planeOffset)
	{
		for (uintptr_t offset = 0; offset < cameraScanEnd; offset += sizeof(float)) {
			const float fieldOfView = Mem::Read<float>(camera + offset);
			if (!isFinite(fieldOfView) || fieldOfView < 0.4f || fieldOfView > 2.6f) continue;

			const float imagePlaneDepth = 1.0f / (2.0f * tanf(fieldOfView / 2.0f));

			for (uintptr_t other = 0; other < cameraScanEnd; other += sizeof(float)) {
				if (other == offset) continue;

				const float candidate = Mem::Read<float>(camera + other);
				if (std::abs(candidate - imagePlaneDepth) <= 0.001f) {
					fovOffset = offset;
					planeOffset = other;
					return true;
				}
			}
		}

		return false;
	}
}

void Dump::Camera() {
	uintptr_t workspace = Roblox::FindFirstChild(Globals::dataModel, "Workspace");
	uintptr_t currentCamera = Roblox::FindFirstChild(workspace, "Camera");
	uintptr_t camera2 = Roblox::FindFirstChild(workspace, "Camera2");
	uintptr_t camera3 = Roblox::FindFirstChild(workspace, "Camera3");

	if (!currentCamera) {
		Logger::Log(Logger::Level::Warning, "No Camera in Workspace — is the client in a game?");
	}

	Helper::DoBasicScan(BasicScanConfig<uintptr_t>(
		"CurrentCamera",
		"Workspace",
		{ workspace },
		{ currentCamera }
	));

	const uintptr_t frameOffset = findCameraFrame(currentCamera);

	if (frameOffset > 0) {
		Globals::offsets.add("Position", "Camera", frameOffset + framePositionDelta, "Vector3");
		Globals::offsets.add("Rotation", "Camera", frameOffset, "Matrix3x3");
	}
	else {
		// Nothing shaped like a CFrame: fall back to the values the dump game spawns
		// with, which is what this dumper did before.
		Helper::DoBasicScan(BasicScanConfig<Vector3>(
			"Position",
			"Camera",
			{ currentCamera },
			{ Vector3(0.f, 7.733f, 12.074f) }
		));
	}

	uintptr_t camRotOffset = frameOffset;

	if (camRotOffset == 0) {
		while (true) {
			if (camRotOffset >= 0xFFFF) {
				camRotOffset = 0;
				Logger::Log(Logger::Level::Warning, "CameraRotation dump stalled, try rejoining the game.");
				break;
			};

			Matrix3x3 rotation = Mem::Read<Matrix3x3>(currentCamera + camRotOffset);
			Vector3 rotationVector = rotation.MatrixToEulerAngles();

			if (abs(rotationVector.x - 15) <= 0.1f) {
				break;
			}

			camRotOffset++;
		}
		Globals::offsets.add("Rotation", "Camera", camRotOffset, "Matrix3x3");
	}

	uintptr_t players = Roblox::FindFirstChild(Globals::dataModel, "Players");
	uintptr_t localPlayer = Roblox::GetChildren(players)[0];
	uintptr_t character = Roblox::FindFirstChild(workspace, Roblox::GetName(localPlayer));
	uintptr_t humanoid = Roblox::FindFirstChild(character, "Humanoid");

	Helper::DoBasicScan(BasicScanConfig<uintptr_t>(
		"CameraSubject",
		"Camera",
		{ currentCamera },
		{ humanoid }
	));

	uintptr_t fovOffset = 0;
	uintptr_t planeOffset = 0;
	float fieldOfView = 1.3166f;

	if (findFieldOfView(currentCamera, fovOffset, planeOffset)) {
		fieldOfView = Mem::Read<float>(currentCamera + fovOffset);
		Globals::offsets.add("FieldOfView", "Camera", fovOffset, "float");
		Globals::offsets.add("ImagePlaneDepth", "Camera", planeOffset, "float");
	}
	else {
		Helper::DoBasicScan(BasicScanConfig<float>(
			"FieldOfView",
			"Camera",
			{ currentCamera },
			{ fieldOfView }
		));

		float imagePlaneDepth = 1.0f / (2.0f * tanf(fieldOfView / 2.0f));
		Helper::DoBasicScan(BasicScanConfig<float>(
			"ImagePlaneDepth",
			"Camera",
			{ currentCamera },
			{ imagePlaneDepth }
		));
	}

	RbxDumper::Offset zoomMinDistance = Helper::DoBasicScan(BasicScanConfig<float>(
		"MinZoomDistance",
		"Player",
		{ localPlayer },
		{ 0.528f }
	));

	Helper::DoBasicScan(BasicScanConfig<float>(
		"MaxZoomDistance",
		"Player",
		{ localPlayer },
		{ 128.f }
	));

	Helper::DoBasicScan(BasicScanConfig<__int32>(
		"CameraMode",
		"Player",
		{ localPlayer },
		{ 0 },
		zoomMinDistance.value
	));

	Helper::DoBasicScan(BasicScanConfig<__int32>(
		"CameraType",
		"Camera",
		{ currentCamera },
		{ 5 },
		0x100
	));

	Globals::UpdateResolution();

	// Both of these are matched against the window size. A minimized client has
	// no size, so writing the failed 0 would be worse than omitting the key.
	if (Globals::windowDetected) {
		Helper::DoBasicScan(BasicScanConfig<int16_t>(
			"Viewport",
			"Camera",
			{ currentCamera },
			{ static_cast<int16_t>(Globals::windowWidth) }
		));

		Helper::DoBasicScan(BasicScanConfig<Vector2>(
			"ViewportSize",
			"Camera",
			{ currentCamera },
			{ Globals::windowResolution }
		));
	}
}
