"""Offline sea pack commands."""
import argparse
from pathlib import Path

from ferrydata.sea import build, verify
from ferrydata.sea.pack import BOUNDARY

parser=argparse.ArgumentParser(description='Estimated harbor sea exposure; not for navigation')
parser.add_argument('command',choices=('build','verify'))
parser.add_argument('--harbor',type=Path,default=Path('data/processed/harbor'))
parser.add_argument('--out',type=Path)
parser.add_argument('--boundary',type=Path,default=BOUNDARY)
args=parser.parse_args()
if args.command=='build':
	result=build(args.harbor,args.out,boundary=args.boundary)
else:
	result=verify(args.out or args.harbor/'sea',args.harbor,boundary=args.boundary)
print(f"{result['format']}: {result['rows']} x {result['cols']} nodes, {result['sector_count']} sectors")
