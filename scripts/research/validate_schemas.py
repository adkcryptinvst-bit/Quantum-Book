import json, sys, glob, os
from jsonschema import Draft202012Validator
from referencing import Registry, Resource
d=sys.argv[1]
schemas={}
for f in glob.glob(os.path.join(d,"*.schema.json")):
    s=json.load(open(f,encoding="utf-8")); Draft202012Validator.check_schema(s); schemas[os.path.basename(f)]=s
reg=Registry().with_resources([(s["$id"],Resource.from_contents(s)) for s in schemas.values()])
pick={"trade":"trade","book_delta":"book","book_snapshot":"book","funding":"funding","open_interest":"open-interest","liquidation":"liquidation","candle":"candle","quality":"quality"}
bad=0
for f in sorted(glob.glob(os.path.join(d,"examples","*.json"))):
    x=json.load(open(f,encoding="utf-8")); name=(pick[x["type"]] if "type" in x else "instrument")+".schema.json"
    errs=list(Draft202012Validator(schemas[name],registry=reg).iter_errors(x))
    print(("OK  " if not errs else "ERR ")+os.path.basename(f), "" if not errs else errs[0].message); bad+=bool(errs)
# negative checks
neg=json.load(open(os.path.join(d,"examples","trade-bybit.json"))); neg["price"]="5.967e4"; neg["extra"]=1
errs=list(Draft202012Validator(schemas["trade.schema.json"],registry=reg).iter_errors(neg))
print("negative (exponent price + unknown field) rejected:", len(errs)>=2)
sys.exit(bad)
