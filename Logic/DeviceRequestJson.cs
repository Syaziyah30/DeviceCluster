using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Model.ModelRequest;

namespace Logic
{
	// Turns a user-supplied JSON document into a DevicePredictRequest, with the checks the
	// pipeline relies on. Shared by every caller that accepts devices as JSON (the console
	// app reading a file, the web API receiving an upload) so they all accept exactly the
	// same format and reject bad input with the same messages.
	//
	// Expected shape — the same envelope the pipeline already writes as {project}_devices.json:
	//
	//   {
	//     "project_code":  "A1825",
	//     "customer_code": "UGS",
	//     "data_ids":      ["CR1201", "CR1202", "PU1201"]
	//   }
	//
	// Property names are case-insensitive. Device IDs are trimmed, stripped of a stray byte-order
	// mark, and de-duplicated (case-insensitive) — the first spelling wins.
	public static class DeviceRequestJson
	{
		private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

		public const string ExpectedFormat =
			"{ \"project_code\": \"A1825\", \"customer_code\": \"UGS\", \"data_ids\": [\"CR1201\", \"CR1202\"] }";

		// Throws FormatException with a message meant to be shown to the person who supplied the file.
		public static DevicePredictRequest Parse(string json)
		{
			if (string.IsNullOrWhiteSpace(json))
				throw new FormatException("The JSON is empty.");

			DevicePredictRequest? request;
			try
			{
				request = JsonSerializer.Deserialize<DevicePredictRequest>(json, Options);
			}
			catch (JsonException ex)
			{
				throw new FormatException($"The JSON could not be read: {ex.Message} Expected: {ExpectedFormat}");
			}

			if (request is null)
				throw new FormatException($"The JSON has no content. Expected: {ExpectedFormat}");

			var problems = new List<string>();
			if (string.IsNullOrWhiteSpace(request.project_code)) problems.Add("\"project_code\" is missing");
			if (string.IsNullOrWhiteSpace(request.customer_code)) problems.Add("\"customer_code\" is missing");

			var ids = (request.data_ids ?? new List<string>())
				.Where(id => id != null)
				.Select(id => id.Replace("﻿", "").Trim())
				.Where(id => id.Length > 0)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();
			if (ids.Count == 0) problems.Add("\"data_ids\" has no device IDs");

			if (problems.Count > 0)
				throw new FormatException($"{string.Join("; ", problems)}. Expected: {ExpectedFormat}");

			return new DevicePredictRequest
			{
				project_code = request.project_code.Trim().ToUpperInvariant(),
				customer_code = request.customer_code.Trim().ToUpperInvariant(),
				data_ids = ids
			};
		}
	}
}
