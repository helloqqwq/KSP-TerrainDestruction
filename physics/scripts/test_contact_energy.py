import numpy as np
rng=np.random.default_rng(0)
def skew(r):
    x,y,z=r
    return np.array([[0,-z,y],[z,0,-x],[-y,x,0]],float)
for trial in range(5):
    M=10.0; Ibody=np.diag([1,2,3.0]); R=np.eye(3); Iw=R@Ibody@R.T
    V=rng.normal(size=3); W=rng.normal(size=3)
    n=20; m=rng.random(n)*2+0.1; r=rng.normal(size=(n,3))*0.2; v=rng.normal(size=(n,3))*5
    S=sum(mi*skew(ri) for mi,ri in zip(m,r))
    C=sum(mi*((ri@ri)*np.eye(3)-np.outer(ri,ri)) for mi,ri in zip(m,r))
    Pc=(m[:,None]*v).sum(0); Lc=sum(mi*np.cross(ri,vi) for mi,ri,vi in zip(m,r,v))
    a=M+m.sum(); P=M*V+Pc; L=Iw@W+Lc; B=Iw+C
    Mmat=B+(1/a)*(S@S); rhs=L-(1/a)*(S@P)
    Wn=np.linalg.solve(Mmat,rhs); Vn=(P+S@Wn)/a
    # post contact velocities from constraint
    vn=Vn[None,:]+np.cross(Wn[None,:],r)
    E0=0.5*M*V@V+0.5*W@Iw@W+0.5*np.sum(m*np.sum(v*v,axis=1))
    E1=0.5*M*Vn@Vn+0.5*Wn@Iw@Wn+0.5*np.sum(m*np.sum(vn*vn,axis=1))
    # conservation checks
    dP=M*Vn+np.sum(m[:,None]*vn,axis=0)-(M*V+Pc)
    dL=Iw@Wn+sum(mi*np.cross(ri,vi) for mi,ri,vi in zip(m,r,vn))-(Iw@W+Lc)
    print(trial, 'E0',E0,'E1',E1,'dE',E1-E0,'dP',np.linalg.norm(dP),'dL',np.linalg.norm(dL))

