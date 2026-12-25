"""Ayn two-step sign-in (authenticator, recovery codes, Google-only admins, fixed owner). Local API on :5301 with
RateLimiting__AuthPermitLimit=500; reset first: dotnet PosApi.dll --reset-admin-2fa admin@possa.local"""
import json, urllib.request, urllib.error, hmac, hashlib, struct, time, base64
B="http://127.0.0.1:5301"; H={"Content-Type":"application/json","Host":"admin.localtest.me"}
def call(m,p,b=None,t=None):
    h=dict(H); 
    if t: h["Authorization"]="Bearer "+t
    r=urllib.request.Request(B+p,method=m,data=None if b is None else json.dumps(b).encode(),headers=h)
    try:
        with urllib.request.urlopen(r,timeout=30) as x: return x.status, json.loads(x.read() or b"null")
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b"{}")
def totp(secret, step=None):
    key=base64.b32decode(secret+"="*((8-len(secret)%8)%8)); step=int(time.time()//30) if step is None else step
    h=hmac.new(key,struct.pack(">Q",step),hashlib.sha1).digest(); o=h[-1]&15
    return "%06d"%((struct.unpack(">I",h[o:o+4])[0]&0x7fffffff)%1000000)
ok=lambda n,c: print(("PASS " if c else "FAIL ")+n)
print("options", call("GET","/api/sa/auth/options"))
st,r=call("POST","/api/sa/auth/login",{"identifier":"admin@possa.local","password":"wrong"}); ok("wrong password refused",st==401)
st,r=call("POST","/api/sa/auth/login",{"identifier":"admin@possa.local","password":"Script@2026","otp":"1234"})
ok("old fixed code no longer signs in (no token)", st==200 and "accessToken" not in r and r.get("twoFactor")=="enroll")
sec=r["enroll"]["secret"]; ok("QR uri", r["enroll"]["uri"].startswith("otpauth://totp/"))
st,e=call("POST","/api/sa/auth/totp/enroll",{"stepToken":r["stepToken"],"code":"000000"}); ok("wrong enroll code refused",st==401)
st,e=call("POST","/api/sa/auth/totp/enroll",{"stepToken":r["stepToken"],"code":totp(sec)}); ok("enroll ok + token + 10 recovery codes", st==200 and e.get("accessToken") and len(e.get("recoveryCodes",[]))==10 and e.get("isOwner"))
rec=e["recoveryCodes"]
st,r2=call("POST","/api/sa/auth/login",{"identifier":"admin@possa.local","password":"Script@2026"}); ok("next sign-in asks for the code",r2.get("twoFactor")=="verify" and "enroll" not in r2)
st,v=call("POST","/api/sa/auth/totp",{"stepToken":r2["stepToken"],"code":totp(sec)}); ok("same code reused refused (replay)", st==401)
st,v=call("POST","/api/sa/auth/totp",{"stepToken":r2["stepToken"],"code":totp(sec,int(time.time()//30)+1)}); ok("next code signs in",st==200 and v.get("accessToken"))
tok=v["accessToken"]
st,r3=call("POST","/api/sa/auth/login",{"identifier":"admin@possa.local","password":"Script@2026"})
st,v=call("POST","/api/sa/auth/totp",{"stepToken":r3["stepToken"],"code":rec[0]}); ok("recovery code signs in once",st==200 and v.get("usedRecovery") and v.get("recoveryLeft")==9)
st,r4=call("POST","/api/sa/auth/login",{"identifier":"admin@possa.local","password":"Script@2026"})
st,v=call("POST","/api/sa/auth/totp",{"stepToken":r4["stepToken"],"code":rec[0]}); ok("same recovery code refused the second time",st==401)
bad=r4["stepToken"][:-2]+("00" if not r4["stepToken"].endswith("00") else "11")
st,v=call("POST","/api/sa/auth/totp",{"stepToken":bad,"code":"123456"}); ok("tampered step token refused",st==401 and v.get("code")=="step_expired")
for i in range(6): st,v=call("POST","/api/sa/auth/totp",{"stepToken":r4["stepToken"],"code":"111111"})
ok("brute force on one step token stopped",st in (429,))
st,g=call("POST","/api/sa/auth/google",{"credential":"x.y.z"}); ok("Google off without client id",st==404)
# admins: create google admin, owner protections
st,a=call("POST","/api/sa/admins",{"username":"qa-google","name":"QA Google","email":"qa.google.%d@example.com"%int(time.time()),"signIn":"google"},tok)
ok("Google admin created without a password", st==200 and a.get("signIn")=="google" and a.get("temporaryPassword") is None)
st,lst=call("GET","/api/sa/admins",None,tok)
me=[x for x in lst if x["isOwner"]][0]; g=[x for x in lst if x["username"]=="qa-google"][0]
ok("list shows owner, method, 2FA", me["twoFactor"] and g["signIn"]=="google" and not g["twoFactor"])
st,x=call("POST",f"/api/sa/admins/{me['id']}/status",{"active":False},tok); ok("owner cannot be switched off",st==422)
st,x=call("POST",f"/api/sa/admins/{me['id']}/expiry",{"expiresOn":"2030-01-01"},tok); ok("owner gets no end date",st==422)
st,x=call("POST",f"/api/sa/admins/{me['id']}/reset-2fa",None,tok); ok("owner's authenticator not reset from Ayn",st==422)
st,x=call("POST",f"/api/sa/admins/{g['id']}/reset-2fa",None,tok); ok("owner resets another admin",st==200)
st,x=call("POST","/api/sa/auth/login",{"identifier":"qa-google","password":"anything"}); ok("Google admin cannot use a password",st==401)
