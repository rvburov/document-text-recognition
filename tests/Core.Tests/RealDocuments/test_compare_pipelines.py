"""Release-gate failures must remain visible even when aggregate accuracy looks better."""
import unittest

from compare_pipelines import SHIPPED_SHA, compare, counts


def report(configuration="shipped"):
    rows = []
    for variant in ("vector", "scan300", "scan200-skew"):
        rows.append({"corpus": "fixed", "document": "one", "variant": variant,
                     "partition": "actual-paper", "sourceSha256": "source", "inputSha256": variant,
                     "templateSha256": "template", "regionsSha256": "regions", "fontFamily": "known",
                     "embeddedPageFonts": [], "expected": {"designation": "АБВГ.123456.001", "name": "Корпус", "type": "Спецификация"},
                     "actual": {"designation": "АБВГ.123456.001", "name": "Корпус", "type": "Спецификация"},
                     "expectedFileName": "correct.pdf", "readOutcome": "Exact", "renameOutcome": "Exact", "mustRefuse": None})
    return {"configuration": configuration, "selectedModelSha256": SHIPPED_SHA,
            "coreAssemblySha256": "core", "missing": [], "flags": {"usePdfText": True, "useThirdOpinion": False},
            "corpora": [{"documents": 1}], "results": rows, "counts": counts(rows), "failures": [], "coverage": {}}


class PairedGateTests(unittest.TestCase):
    def compare(self, a, b):
        return compare(a, b, SHIPPED_SHA, ["actual-paper"])

    def test_dropping_a_refused_case_cannot_make_a_candidate_pass(self):
        base, candidate = report(), report("candidate")
        candidate["results"].pop()
        candidate["counts"] = counts(candidate["results"])
        self.assertFalse(self.compare(base, candidate)["dataIntegrityPassed"])

    def test_shared_wrong_answer_is_never_grandfathered_from_the_baseline(self):
        base, candidate = report(), report("candidate")
        for item in (base, candidate):
            item["results"][0]["actual"]["name"] = "Корус"
            item["results"][0]["readOutcome"] = "Wrong"
            item["results"][0]["renameOutcome"] = "Wrong"
            item["counts"] = counts(item["results"])
        result = self.compare(base, candidate)
        self.assertTrue(result["dataIntegrityPassed"])
        self.assertFalse(result["candidateGatePassed"])

    def test_losing_an_exact_case_is_rejected_even_when_another_case_improves(self):
        base, candidate = report(), report("candidate")
        base["results"][1]["readOutcome"] = "Refused"
        candidate["results"][0]["readOutcome"] = "Refused"
        base["counts"], candidate["counts"] = counts(base["results"]), counts(candidate["results"])
        result = self.compare(base, candidate)
        self.assertEqual(result["shipped"]["exact"], result["candidate"]["exact"])
        self.assertFalse(result["candidateGatePassed"])

    def test_changing_only_the_crop_coordinates_invalidates_the_pair(self):
        base, candidate = report(), report("candidate")
        candidate["results"][0]["regionsSha256"] = "different"
        self.assertFalse(self.compare(base, candidate)["dataIntegrityPassed"])


if __name__ == "__main__":
    unittest.main()
