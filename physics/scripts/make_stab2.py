import json, copy, pathlib
root=pathlib.Path(__file__).resolve().parents[1]
b=json.load(open(root/"cases/hp_long_E200_60ms.json",encoding="utf-8"))
b["impact_time"]=0.02; b["settle_time"]=0.002; b["output_every"]=2000
b["material"]["bulk_stiffening"]=0.0; b["material"]["max_log_strain"]=2.0
cases={
 "stab2_base":{},
 "stab2_m20": {"impactor.mass":20.0},
 "stab2_a30": {"impactor.angle_deg":30.0},
 "stab2_m20_cfl05": {"impactor.mass":20.0,"cfl":0.05},
 "stab2_a30_cfl05": {"impactor.angle_deg":30.0,"cfl":0.05},
 "stab2_m20_E400": {"impactor.mass":20.0,"material.young_modulus":4.0e8},
 "stab2_a30_E400": {"impactor.angle_deg":30.0,"material.young_modulus":4.0e8},
}
for name,ov in cases.items():
    c=copy.deepcopy(b); c["name"]=name
    for key,val in ov.items():
        cur=c; ps=key.split(".")
        for p in ps[:-1]: cur=cur[p]
        cur[ps[-1]]=val
    json.dump(c,open(root/f"cases/{name}.json","w",encoding="utf-8"),indent=2)
