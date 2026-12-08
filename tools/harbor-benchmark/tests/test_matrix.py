import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import matrix


class MatrixFileTests(unittest.TestCase):
	def test_committed_matrix_is_what_the_generator_writes(self):
		# run_mac.py runs matrix(); a scenario that exists only in matrix.json cannot be selected.
		committed = json.loads(Path(matrix.__file__).with_name('matrix.json').read_text())
		self.assertEqual(matrix.matrix(), committed)


if __name__ == '__main__':
	unittest.main()
